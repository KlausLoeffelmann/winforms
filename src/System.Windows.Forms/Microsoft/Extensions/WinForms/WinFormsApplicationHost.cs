// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.WinForms;

/// <summary>
///  Serializes host operations for a caller-owned WinForms runtime.
/// </summary>
/// <remarks>
///  <para>
///   The container exposes this adapter as IHost, including to hosted services. The original host
///   remains private. Cancellation bounds individual waits, never the shared shutdown operation.
///  </para>
/// </remarks>
internal sealed class WinFormsApplicationHost : IHost
{
    private readonly IHost _inner;
    private readonly WinFormsApplication _application;
    private readonly StartupCancellation _startupCancellation;
    private readonly Lock _gate = new();
    private Task? _startTask;
    private Task? _stopTask;
    private int _disposed;

    private WinFormsApplicationHost(IHost inner, WinFormsApplication application, StartupCancellation startupCancellation)
    {
        _inner = inner;
        _application = application;
        _startupCancellation = startupCancellation;
    }

    public IServiceProvider Services => _inner.Services;

    internal static WinFormsApplicationHost Build(IHostBuilder builder, WinFormsApplication application)
    {
        WinFormsApplicationHost? adapter = null;
        StartupCancellation startupCancellation = new();
        builder.ConfigureServices((_, services) =>
        {
            ServiceDescriptor? descriptor = services.SingleOrDefault(service => service.ServiceType == typeof(IHost));
            if (descriptor is not { Lifetime: ServiceLifetime.Singleton, ImplementationFactory: { } factory })
            {
                throw new InvalidOperationException(SR.WinFormsApplication_UnsupportedHostBuilder);
            }

            services.Remove(descriptor);
            ObserveStartupCancellation(services, startupCancellation);
            services.AddSingleton<IHost>(provider =>
                adapter = new WinFormsApplicationHost((IHost)factory(provider), application, startupCancellation));
            services.AddSingleton(application);
            services.AddSingleton<IHostedService>(new WinFormsHostStopBarrier(application));
        });

        try
        {
            IHost host = builder.Build();
            if (!ReferenceEquals(host, adapter)
                || !ReferenceEquals(System.ServiceExtensions.GetRequiredService<IHost>(host.Services), adapter)
                || host.Services.GetService(typeof(IHostLifetime)) is not StartupLifetime)
            {
                if (!ReferenceEquals(host, adapter))
                {
                    host.Dispose();
                }

                throw new InvalidOperationException(SR.WinFormsApplication_UnsupportedHostBuilder);
            }

            return adapter!;
        }
        catch
        {
            adapter?.DisposeHost();
            throw;
        }
    }

    private static void ObserveStartupCancellation(IServiceCollection services, StartupCancellation startupCancellation)
    {
        // Generic Host passes its linked startup token to IHostLifetime before it starts services.
        // Keep the original lifetime under a private key so the provider retains its ownership rules.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor descriptor = services[i];
            if (descriptor.ServiceType != typeof(IHostLifetime) || descriptor.IsKeyedService)
            {
                continue;
            }

            object key = new();
            services[i] = ServiceDescriptor.Describe(typeof(IHostLifetime), provider =>
                new StartupLifetime(provider.GetRequiredKeyedService<IHostLifetime>(key), startupCancellation), descriptor.Lifetime);
            services.Add(descriptor switch
            {
                { ImplementationInstance: { } instance } => ServiceDescriptor.KeyedSingleton(typeof(IHostLifetime), key, instance),
                { ImplementationFactory: { } factory } => ServiceDescriptor.DescribeKeyed(
                    typeof(IHostLifetime), key, (provider, _) => factory(provider), descriptor.Lifetime),
                _ => ServiceDescriptor.DescribeKeyed(typeof(IHostLifetime), key, descriptor.ImplementationType!, descriptor.Lifetime)
            });
            return;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_application.IsRunning)
        {
            throw new InvalidOperationException(SR.WinFormsApplication_HostStartRequiresRun);
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return _startTask ??= Task.Run(() => StartCoreAsync(cancellationToken), CancellationToken.None);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using CancellationTokenSource forwardedShutdown = new();
        _startupCancellation.Configure(
            forwardedShutdown,
            cancellationToken,
            System.ServiceExtensions.GetRequiredService<IHostApplicationLifetime>(Services).ApplicationStopping);
        try
        {
            // Finish observing off the cancellation stack, even if a startup continuation ran inline.
            await _inner.StartAsync(forwardedShutdown.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        finally
        {
            _startupCancellation.StopObserving();
        }
    }

    internal bool IsStartupCanceledByShutdown(CancellationToken token) => _startupCancellation.WasCanceledByShutdown(token);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _application.RequestStop();
        lock (_gate)
        {
            if (_disposed != 0 && _stopTask is null)
            {
                return Task.CompletedTask;
            }

            _stopTask ??= Task.Run(StopCoreAsync, CancellationToken.None);
            return _stopTask.WaitAsync(cancellationToken);
        }
    }

    private async Task StopCoreAsync()
    {
        System.ServiceExtensions.GetRequiredService<IHostApplicationLifetime>(Services).StopApplication();
        await _application.UiCompletion.ConfigureAwait(false);
        await _application.CompleteSettingsSaveAsync().ConfigureAwait(false);

        Task? startTask;
        lock (_gate)
        {
            startTask = _startTask;
        }

        if (startTask is not null)
        {
            // StartAsync reports startup failure to the runner; still stop a partially started host.
            await startTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await _inner.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _application.Dispose();
        }
    }

    internal void DisposeHost()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _inner.Dispose();
        }
    }

    /// <summary>
    ///  Observes the actual Generic Host startup token before forwarding to the configured lifetime.
    /// </summary>
    private sealed class StartupLifetime(IHostLifetime inner, StartupCancellation startupCancellation) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            startupCancellation.Observe(cancellationToken);
            return inner.WaitForStartAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);
    }

    /// <summary>
    ///  Attributes linked startup cancellation to a synchronous, adapter-owned shutdown signal.
    /// </summary>
    internal sealed class StartupCancellation
    {
        [ThreadStatic]
        private static StartupCancellation? s_forwardingShutdown;

        private CancellationTokenSource? _forwardedShutdown;
        private CancellationToken _coordinatorToken;
        private CancellationToken _applicationStopping;
        private CancellationToken _hostToken;
        private CancellationTokenRegistration _coordinatorRegistration;
        private CancellationTokenRegistration _stoppingRegistration;
        private CancellationTokenRegistration _hostRegistration;
        private volatile bool _shutdownCanceledStartup;

        internal void Configure(CancellationTokenSource forwardedShutdown, CancellationToken coordinatorToken, CancellationToken applicationStopping)
        {
            _forwardedShutdown = forwardedShutdown;
            _coordinatorToken = coordinatorToken;
            _applicationStopping = applicationStopping;
        }

        internal void Observe(CancellationToken hostToken)
        {
            _hostToken = hostToken;
            _hostRegistration = hostToken.UnsafeRegister(static state =>
            {
                var startup = (StartupCancellation)state!;
                // The timeout may win while shutdown is being forwarded on another thread.
                startup._shutdownCanceledStartup = ReferenceEquals(s_forwardingShutdown, startup);
            }, this);

            // ApplicationStopping also links directly to the host token. Forward ahead of that callback
            // when possible; if the host token was already canceled, retain the ambiguous failure.
            _coordinatorRegistration = _coordinatorToken.UnsafeRegister(static state => ((StartupCancellation)state!).ForwardShutdown(), this);
            _stoppingRegistration = _applicationStopping.UnsafeRegister(static state => ((StartupCancellation)state!).ForwardShutdown(), this);
        }

        private void ForwardShutdown()
        {
            StartupCancellation? previous = s_forwardingShutdown;
            s_forwardingShutdown = this;
            try
            {
                _forwardedShutdown!.Cancel();
            }
            finally
            {
                s_forwardingShutdown = previous;
            }
        }

        internal bool WasCanceledByShutdown(CancellationToken token) =>
            token == _hostToken && token.IsCancellationRequested && _shutdownCanceledStartup;

        internal void StopObserving()
        {
            _coordinatorRegistration.Dispose();
            _stoppingRegistration.Dispose();
            _hostRegistration.Dispose();
        }
    }
}
