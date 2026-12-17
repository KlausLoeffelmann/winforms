// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.WinForms;

namespace System.Windows.Forms.Tests;

/// <summary>
///  Verifies shutdown ordering against the real Generic Host rather than a synthetic host lifetime.
/// </summary>
[Collection("Sequential")]
public class WinFormsApplicationHostingTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void Run_UiInitialization_DefersActivationAndKeepsCleanupOnOwnerDispatch(int registrationPhase, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            int uiThread = Environment.CurrentManagedThreadId;
            RecordingService service = new();
            using Form form = new();
            WinFormsApplication? application = null;
            bool factoryReturned = false;
            bool started = false;
            List<string> events = [];
            form.Disposed += (_, _) => events.Add("dispose-ui");
            using WinFormsApplication runner = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    if (registrationPhase == 0)
                    {
                        Register();
                    }

                    factoryReturned = true;
                    return new ApplicationContext(form);
                })
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            application = runner;
            runner.Lifetime.ApplicationStarted += (_, _) =>
            {
                if (registrationPhase == 1)
                {
                    Register();
                }

                started = true;
            };
            if (registrationPhase == 2)
            {
                form.Shown += (_, _) => form.BeginInvoke(Register);
            }

            runner.Run(TestContext.Current.CancellationToken);

            events.Should().Equal("initialize", "initialized", "cleanup", "dispose-ui");
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);

            void Register()
            {
                application!.RegisterUiInitialization(async cancellationToken =>
                {
                    factoryReturned.Should().BeTrue();
                    started.Should().BeTrue();
                    Application.MessageLoop.Should().BeTrue();
                    SynchronizationContext.Current.Should().BeOfType<WindowsFormsSynchronizationContext>();
                    cancellationToken.IsCancellationRequested.Should().BeFalse();
                    service.StartCount.Should().Be(1);
                    events.Add("initialize");
                    await Task.Yield();
                    Environment.CurrentManagedThreadId.Should().Be(uiThread);
                    events.Add("initialized");
                    form.Close();
                }, async () =>
                {
                    await Task.Yield();
                    Environment.CurrentManagedThreadId.Should().Be(uiThread);
                    form.IsDisposed.Should().BeFalse();
                    service.StopCount.Should().Be(0);
                    service.DisposeCount.Should().Be(0);
                    events.Add("cleanup");
                });
                events.Should().BeEmpty();
            }
        });
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Run_UiInitialization_StopJoinsInitializationBeforeCleanup(
        bool observeCancellation,
        bool hostStop,
        bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            int uiThread = Environment.CurrentManagedThreadId;
            RecordingService service = new();
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<string> events = [];
            Task? stop = null;
            bool responsive = false;
            form.Disposed += (_, _) => events.Add("dispose-ui");
            application.Lifetime.ApplicationStarted += (_, _) => application.RegisterUiInitialization(async cancellationToken =>
            {
                events.Add("initialize");
                form.BeginInvoke(() =>
                {
                    if (hostStop)
                    {
                        stop = application.Host!.StopAsync(CancellationToken.None);
                    }
                    else
                    {
                        form.Close();
                        stop = application.StopAsync();
                    }

                    form.BeginInvoke(() =>
                    {
                        try
                        {
                            responsive = true;
                            cancellationToken.IsCancellationRequested.Should().BeTrue();
                            form.IsDisposed.Should().BeFalse();
                            service.StopCount.Should().Be(0);
                            service.DisposeCount.Should().Be(0);
                            application.UiCompletion.IsCompleted.Should().BeFalse();
                            stop!.IsCompleted.Should().BeFalse();
                            using CancellationTokenSource canceledWait = new();
                            canceledWait.Cancel();
                            application.StopAsync(canceledWait.Token).IsCanceled.Should().BeTrue();
                            events.Should().NotContain("cleanup");
                        }
                        finally
                        {
                            release.TrySetResult();
                        }
                    });
                });
                try
                {
                    if (observeCancellation)
                    {
                        await release.Task.WaitAsync(cancellationToken);
                    }
                    else
                    {
                        await release.Task;
                    }
                }
                finally
                {
                    Environment.CurrentManagedThreadId.Should().Be(uiThread);
                    events.Add("initialized");
                }
            }, async () =>
            {
                await Task.Yield();
                Environment.CurrentManagedThreadId.Should().Be(uiThread);
                responsive.Should().BeTrue();
                form.IsDisposed.Should().BeFalse();
                service.StopCount.Should().Be(0);
                service.DisposeCount.Should().Be(0);
                events.Add("cleanup");
            });

            application.Run(TestContext.Current.CancellationToken);

            stop!.GetAwaiter().GetResult();
            events.Should().Equal("initialize", "initialized", "cleanup", "dispose-ui");
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
        });
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, false)]
    [InlineData(0, false, true)]
    [InlineData(1, true, true)]
    [InlineData(2, false, true)]
    public void Run_UiInitialization_FailureCleansPartialResourceAndReportsAllFailures(
        int failureKind,
        bool cleanupFails,
        bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            RecordingService service = new();
            Exception initializationFailure = failureKind == 2
                ? new OperationCanceledException(new CancellationToken(canceled: true))
                : new InvalidOperationException("Initialization failed.");
            InvalidOperationException cleanupFailure = new("Partial-resource cleanup failed.");
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            bool partialResource = false;
            int cleanupCount = 0;
            int remainingCallbacks = 0;
            application.Lifetime.ApplicationStarted += (_, _) => application.RegisterUiInitialization(_ =>
            {
                partialResource = true;
                application.RegisterUiShutdown(() =>
                {
                    remainingCallbacks++;
                    return ValueTask.CompletedTask;
                });
                if (failureKind == 0)
                {
                    throw initializationFailure;
                }

                return FailAsync();
            }, async () =>
            {
                await Task.Yield();
                partialResource.Should().BeTrue();
                form.IsDisposed.Should().BeFalse();
                service.StopCount.Should().Be(0);
                service.DisposeCount.Should().Be(0);
                partialResource = false;
                cleanupCount++;
                if (cleanupFails)
                {
                    throw cleanupFailure;
                }
            });

            Exception? failure = Record.Exception(() => application.Run(TestContext.Current.CancellationToken));

            if (cleanupFails)
            {
                failure.Should().BeOfType<AggregateException>()
                    .Which.InnerExceptions.Should().Equal(initializationFailure, cleanupFailure);
            }
            else
            {
                failure.Should().BeSameAs(initializationFailure);
            }

            Record.Exception(() => application.StopAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult())
                .Should().BeSameAs(failure);
            partialResource.Should().BeFalse();
            cleanupCount.Should().Be(1);
            remainingCallbacks.Should().Be(1);
            form.IsDisposed.Should().BeTrue();
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);

            async ValueTask FailAsync()
            {
                await Task.Yield();
                throw initializationFailure;
            }
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void Run_UiInitialization_StopOrFailureBeforeDispatchDoesNotActivateResource(int source, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            InvalidOperationException expected = new("Startup failed before dispatch.");
            RecordingService service = new();
            using Form form = new();
            WinFormsApplication? application = null;
            int initialized = 0;
            int cleaned = 0;
            using WinFormsApplication runner = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    application!.RegisterUiInitialization(_ =>
                    {
                        initialized++;
                        return ValueTask.CompletedTask;
                    }, () =>
                    {
                        cleaned++;
                        return ValueTask.CompletedTask;
                    });
                    if (source == 1)
                    {
                        throw expected;
                    }

                    return new ApplicationContext(form);
                })
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            application = runner;
            if (source == 0)
            {
                runner.Lifetime.ApplicationStarted += (_, _) => _ = runner.StopAsync();
            }
            else if (source == 2)
            {
                form.Load += (_, _) => _ = runner.StopAsync();
            }
            else if (source == 3)
            {
                runner.Lifetime.ApplicationStarted += (_, _) => throw expected;
            }

            if (source is 0 or 2)
            {
                runner.Run(TestContext.Current.CancellationToken);
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() =>
                    runner.Run(TestContext.Current.CancellationToken)).Should().BeSameAs(expected);
            }

            initialized.Should().Be(0);
            cleaned.Should().Be(0);
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
            using Form next = new();
            bool nextDispatched = false;
            next.Shown += (_, _) => next.BeginInvoke(() =>
            {
                nextDispatched = true;
                next.Close();
            });
            Application.Run(next);
            nextDispatched.Should().BeTrue();
            initialized.Should().Be(0);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_UiInitialization_ReentrantStopCannotCleanUpBeforeInitializationReturns(bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder().UseStartupForm(form).Build();
            bool initialized = false;
            int cleaned = 0;
            application.Lifetime.ApplicationStarted += (_, _) => application.RegisterUiInitialization(async _ =>
            {
                form.Close();
                Application.DoEvents();
                form.IsDisposed.Should().BeFalse();
                cleaned.Should().Be(0);
                await Task.Yield();
                initialized = true;
            }, () =>
            {
                initialized.Should().BeTrue();
                cleaned++;
                return ValueTask.CompletedTask;
            });

            application.Run(TestContext.Current.CancellationToken);

            cleaned.Should().Be(1);
        });
    }

    [Fact]
    public void Run_UiInitialization_RegistrationRequiresOwnerAndOnePairPerRun()
    {
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder().UseStartupForm(form).Build();
            Assert.Throws<ArgumentNullException>(() =>
                application.RegisterUiInitialization(null!, () => ValueTask.CompletedTask));
            Assert.Throws<ArgumentNullException>(() =>
                application.RegisterUiInitialization(_ => ValueTask.CompletedTask, null!));
            Assert.Throws<InvalidOperationException>(() =>
                application.RegisterUiInitialization(_ => ValueTask.CompletedTask, () => ValueTask.CompletedTask));
            application.Lifetime.ApplicationStarted += (_, _) =>
            {
                Task.Run(() => Assert.Throws<InvalidOperationException>(() =>
                    application.RegisterUiInitialization(_ => ValueTask.CompletedTask, () => ValueTask.CompletedTask)))
                    .GetAwaiter().GetResult();
                application.RegisterUiInitialization(_ =>
                {
                    form.BeginInvoke(form.Close);
                    return ValueTask.CompletedTask;
                }, () => ValueTask.CompletedTask);
                Assert.Throws<InvalidOperationException>(() =>
                    application.RegisterUiInitialization(_ => ValueTask.CompletedTask, () => ValueTask.CompletedTask));
            };

            application.Run(TestContext.Current.CancellationToken);

            Assert.Throws<ObjectDisposedException>(() =>
                application.RegisterUiInitialization(_ => ValueTask.CompletedTask, () => ValueTask.CompletedTask));
        });
    }

    [Fact]
    public void Run_UiInitialization_ContextWithoutMainFormKeepsDispatchAliveForCleanup()
    {
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() => new ApplicationContext())
                .Build();
            bool cleaned = false;
            application.Lifetime.ApplicationStarted += (_, _) => application.RegisterUiInitialization(async _ =>
            {
                await Task.Yield();
                Application.Exit();
            }, async () =>
            {
                await Task.Yield();
                Application.MessageLoop.Should().BeTrue();
                application.UiCompletion.IsCompleted.Should().BeFalse();
                cleaned = true;
            });

            application.Run(TestContext.Current.CancellationToken);

            cleaned.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_UiInitialization_CustomContextIsRejectedBeforeActivation(bool registerInFactory)
    {
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            WinFormsApplication? application = null;
            int initialized = 0;
            int cleaned = 0;
            using WinFormsApplication runner = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    if (registerInFactory)
                    {
                        Register();
                    }

                    return new CustomInitializationContext();
                })
                .Build();
            application = runner;
            if (!registerInFactory)
            {
                runner.Lifetime.ApplicationStarted += (_, _) => Register();
            }

            InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() =>
                runner.Run(TestContext.Current.CancellationToken));

            failure.Message.Should().Be(SR.WinFormsApplication_UiInitializationRegistration);
            initialized.Should().Be(0);
            cleaned.Should().Be(0);

            void Register() => application!.RegisterUiInitialization(_ =>
            {
                initialized++;
                return ValueTask.CompletedTask;
            }, () =>
            {
                cleaned++;
                return ValueTask.CompletedTask;
            });
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    public void Run_AsyncUiShutdown_KeepsDispatchAndHostAliveUntilCleanup(int source, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            int uiThread = Environment.CurrentManagedThreadId;
            RecordingService service = new();
            using CancellationTokenSource runCancellation = new();
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<string> events = [];
            Task? stop = null;
            Task? repeatedStop = null;
            int cleanupCount = 0;
            bool responsive = false;
            form.Disposed += (_, _) => events.Add("dispose-ui");
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                application.RegisterUiShutdown(async () =>
                {
                    cleanupCount++;
                    Environment.CurrentManagedThreadId.Should().Be(uiThread);
                    form.BeginInvoke(() =>
                    {
                        responsive = true;
                        try
                        {
                            form.IsDisposed.Should().BeFalse();
                            application.UiCompletion.IsCompleted.Should().BeFalse();
                            service.StopCount.Should().Be(0);
                            service.DisposeCount.Should().Be(0);
                            stop?.IsCompleted.Should().BeFalse();
                            repeatedStop = application.StopAsync();
                            repeatedStop.IsCompleted.Should().BeFalse();
                            using CancellationTokenSource canceledWait = new();
                            canceledWait.Cancel();
                            application.StopAsync(canceledWait.Token).IsCanceled.Should().BeTrue();
                            form.Close();
                            form.IsDisposed.Should().BeFalse();
                            Assert.Throws<InvalidOperationException>(() =>
                                application.RegisterUiShutdown(() => ValueTask.CompletedTask));
                        }
                        finally
                        {
                            release.TrySetResult();
                        }
                    });
                    await release.Task;
                    Environment.CurrentManagedThreadId.Should().Be(uiThread);
                    form.IsDisposed.Should().BeFalse();
                    events.Add("cleanup");
                });
                switch (source)
                {
                    case 0:
                        form.Close();
                        form.IsDisposed.Should().BeFalse();
                        break;
                    case 1:
                        stop = application.StopAsync();
                        break;
                    case 2:
                        application.Host!.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                        break;
                    case 3:
                        stop = application.Host!.StopAsync(CancellationToken.None);
                        break;
                    case 4:
                        Application.Exit();
                        break;
                    case 5:
                        application.StartupContext!.ExitThread();
                        break;
                    case 6:
                        Application.ExitThread();
                        break;
                    default:
                        runCancellation.Cancel();
                        break;
                }
            });

            if (source == 7)
            {
                Assert.Throws<OperationCanceledException>(() => application.Run(runCancellation.Token));
                Assert.Throws<OperationCanceledException>(() => repeatedStop!.GetAwaiter().GetResult());
            }
            else
            {
                application.Run(TestContext.Current.CancellationToken);
                repeatedStop!.GetAwaiter().GetResult();
            }

            stop?.GetAwaiter().GetResult();
            responsive.Should().BeTrue();
            cleanupCount.Should().Be(1);
            events.Should().Equal("cleanup", "dispose-ui");
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
            Application.MessageLoop.Should().BeFalse();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_AsyncUiShutdown_FailuresDoNotSkipRemainingCallbacksOrHostCleanup(bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            RecordingService service = new();
            InvalidOperationException first = new("First cleanup failed.");
            InvalidOperationException second = new("Second cleanup failed.");
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            Task? stop = null;
            int callbacks = 0;
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                application.RegisterUiShutdown(() => throw first);
                application.RegisterUiShutdown(async () =>
                {
                    await Task.Yield();
                    form.IsDisposed.Should().BeFalse();
                    throw second;
                });
                application.RegisterUiShutdown(() =>
                {
                    callbacks++;
                    service.StopCount.Should().Be(0);
                    return ValueTask.CompletedTask;
                });
                stop = application.StopAsync();
            });

            AggregateException failure = Assert.Throws<AggregateException>(() =>
                application.Run(TestContext.Current.CancellationToken));

            failure.InnerExceptions.Should().Equal(first, second);
            Assert.Throws<AggregateException>(() => stop!.GetAwaiter().GetResult()).Should().BeSameAs(failure);
            callbacks.Should().Be(1);
            form.IsDisposed.Should().BeTrue();
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
        });
    }

    [Fact]
    public void Run_AsyncUiShutdown_ContextWithoutMainFormDefersApplicationExit()
    {
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() => new ApplicationContext())
                .Build();
            bool cleaned = false;
            application.Lifetime.ApplicationStarted += (_, _) => SynchronizationContext.Current!.Post(_ =>
            {
                application.RegisterUiShutdown(async () =>
                {
                    await Task.Yield();
                    Application.MessageLoop.Should().BeTrue();
                    application.UiCompletion.IsCompleted.Should().BeFalse();
                    cleaned = true;
                });
                Application.Exit();
                application.UiCompletion.IsCompleted.Should().BeFalse();
            }, null);

            application.Run(TestContext.Current.CancellationToken);

            cleaned.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Run_AsyncUiShutdown_ResumesAcceptedCloseWithoutReplayingEvents(bool applicationExit, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder().UseStartupForm(form).Build();
            List<(string Event, CloseReason Reason)> events = [];
            bool rejectClose = true;
            form.FormClosing += (_, e) =>
            {
                e.Cancel = rejectClose || events.Count != 0;
                events.Add(("closing", e.CloseReason));
            };
            form.FormClosed += (_, e) => events.Add(("closed", e.CloseReason));
            form.Disposed += (_, _) => events.Add(("disposed", CloseReason.None));
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                application.RegisterUiShutdown(async () =>
                {
                    await Task.Yield();
                    form.IsDisposed.Should().BeFalse();
                    events.Add(("cleanup", CloseReason.None));
                    form.Close();
                    Application.Exit();
                });

                Close();
                form.IsDisposed.Should().BeFalse();
                events.Should().ContainSingle();
                events.Clear();
                rejectClose = false;
                Close();
                Close();
                events.Should().ContainSingle();

                void Close()
                {
                    if (applicationExit)
                    {
                        CancelEventArgs exit = new();
                        Application.Exit(exit);
                        exit.Cancel.Should().Be(rejectClose);
                    }
                    else
                    {
                        form.Close();
                    }
                }
            });

            application.Run(TestContext.Current.CancellationToken);

            CloseReason reason = applicationExit ? CloseReason.ApplicationExitCall : CloseReason.UserClosing;
            events.Should().Equal(("closing", reason), ("cleanup", CloseReason.None), ("closed", reason), ("disposed", CloseReason.None));
        });
    }

    [Fact]
    public void Run_AsyncUiShutdown_CanceledUserCloseDoesNotCommitShutdown()
    {
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder().UseStartupForm(form).Build();
            bool rejectClose = true;
            int callbacks = 0;
            form.FormClosing += (_, e) => e.Cancel = rejectClose;
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                application.RegisterUiShutdown(() =>
                {
                    callbacks++;
                    return ValueTask.CompletedTask;
                });
                form.Close();
                callbacks.Should().Be(0);
                form.IsDisposed.Should().BeFalse();
                rejectClose = false;
                form.Close();
            });

            application.Run(TestContext.Current.CancellationToken);

            callbacks.Should().Be(1);
            form.IsDisposed.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Run_AsyncUiShutdown_PreservesApplicationExitDuringDeferredFormClose(bool cancelExit, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        using ManualResetEventSlim secondReady = new();
        using ManualResetEventSlim secondExited = new();
        using CancellationTokenSource watchdog = new(TimeSpan.FromSeconds(10));
        Form? secondForm = null;
        int secondClosing = 0;
        int secondClosed = 0;
        Thread secondSta = new(() =>
        {
            using Form form = new();
            secondForm = form;
            form.FormClosing += (_, e) =>
            {
                if (e.CloseReason == CloseReason.ApplicationExitCall)
                {
                    secondClosing++;
                    e.Cancel = cancelExit;
                }
            };
            form.FormClosed += (_, e) =>
            {
                if (e.CloseReason == CloseReason.ApplicationExitCall)
                {
                    secondClosed++;
                }
            };
            form.Shown += (_, _) => form.BeginInvoke(() => secondReady.Set());
            Application.Run(form);
            secondExited.Set();
        }) { IsBackground = true };
        secondSta.SetApartmentState(ApartmentState.STA);
        secondSta.Start();
        try
        {
            secondReady.Wait(watchdog.Token);
            RunOnSta(() =>
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                using Form form = new();
                using Form owned = new();
                using WinFormsApplication application = WinFormsApplication.CreateBuilder().UseStartupForm(form).Build();
                List<CloseReason> closing = [];
                List<CloseReason> closed = [];
                List<CloseReason> ownedClosing = [];
                List<CloseReason> ownedClosed = [];
                int cleanupCount = 0;
                form.FormClosing += (_, e) => closing.Add(e.CloseReason);
                form.FormClosed += (_, e) => closed.Add(e.CloseReason);
                owned.FormClosing += (_, e) => ownedClosing.Add(e.CloseReason);
                owned.FormClosed += (_, e) => ownedClosed.Add(e.CloseReason);
                form.Shown += (_, _) => form.BeginInvoke(() =>
                {
                    owned.Show(form);
                    application.RegisterUiShutdown(async () =>
                    {
                        cleanupCount++;
                        await Task.Yield();
                        CancelEventArgs exit = new();
                        Application.Exit(exit);
                        exit.Cancel.Should().Be(cancelExit);
                        if (!cancelExit)
                        {
                            Application.Exit();
                        }

                        form.IsDisposed.Should().BeFalse();
                        secondExited.IsSet.Should().BeFalse();
                    });
                    form.Close();
                });

                application.Run(watchdog.Token);

                cleanupCount.Should().Be(1);
                closing.Should().Equal(CloseReason.UserClosing);
                closed.Should().Equal(CloseReason.UserClosing);
                ownedClosing.Should().Equal(CloseReason.FormOwnerClosing);
                ownedClosed.Should().Equal(CloseReason.FormOwnerClosing);
                form.IsDisposed.Should().BeTrue();
            });

            secondClosing.Should().Be(1);
            secondClosed.Should().Be(cancelExit ? 0 : 1);
            if (cancelExit)
            {
                secondExited.IsSet.Should().BeFalse();
            }
            else
            {
                secondExited.Wait(watchdog.Token);
            }
        }
        finally
        {
            if (!secondExited.IsSet && secondForm is { IsHandleCreated: true } form)
            {
                form.BeginInvoke(() => Application.ExitThread());
            }

            secondSta.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_AsyncUiShutdown_RegistrationRequiresOwnerDispatchAndReportsForcedLoopExit(bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using Form form = new();
            int featureShutdowns = 0;
            int settingsPreparations = 0;
            int settingsSaves = 0;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .ConfigureApplicationFeatures(features =>
                {
                    features.Shutdown += (_, _) => featureShutdowns++;
                    features.PrepareSettingsSave = _ =>
                    {
                        settingsPreparations++;
                        return () =>
                        {
                            settingsSaves++;
                            return Task.CompletedTask;
                        };
                    };
                })
                .Build();
            Assert.Throws<ArgumentNullException>(() => application.RegisterUiShutdown(null!));
            Assert.Throws<InvalidOperationException>(() =>
                application.RegisterUiShutdown(() => ValueTask.CompletedTask));
            int callbacks = 0;
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                Task.Run(() => Assert.Throws<InvalidOperationException>(() =>
                    application.RegisterUiShutdown(() => ValueTask.CompletedTask))).GetAwaiter().GetResult();
                application.RegisterUiShutdown(() =>
                {
                    callbacks++;
                    return ValueTask.CompletedTask;
                });
                PInvoke.PostQuitMessage(0);
            });

            InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() =>
                application.Run(TestContext.Current.CancellationToken));

            failure.Message.Should().Be(SR.WinFormsApplication_UiShutdownInterrupted);
            callbacks.Should().Be(0);
            featureShutdowns.Should().Be(0);
            settingsPreparations.Should().Be(0);
            settingsSaves.Should().Be(0);
            form.IsDisposed.Should().BeTrue();
            Assert.Throws<ObjectDisposedException>(() =>
                application.RegisterUiShutdown(() => ValueTask.CompletedTask));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Run_UserCloseWithConcurrentHostStop_DoesNotQuitNextLifetime(bool componentManager, bool stopAlreadyPosted)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            for (int cycle = 0; cycle < 2; cycle++)
            {
                using Form form = new();
                using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                    .UseStartupForm(form)
                    .UseHost(new HostBuilder())
                    .Build();
                using ManualResetEventSlim hostStopEchoed = new();
                var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
                using CancellationTokenRegistration registration = lifetime.ApplicationStopping.Register(hostStopEchoed.Set);
                application.Lifetime.ApplicationStopping += (_, _) =>
                    hostStopEchoed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).Should().BeTrue();
                bool dispatched = false;
                Task? stop = null;
                form.Shown += (_, _) => form.BeginInvoke(() =>
                {
                    dispatched = true;
                    if (stopAlreadyPosted)
                    {
                        stop = application.StopAsync();
                    }

                    form.Close();
                });

                application.Run(TestContext.Current.CancellationToken);
                stop?.GetAwaiter().GetResult();

                dispatched.Should().BeTrue($"lifetime {cycle} must dispatch before shutdown");
                form.IsDisposed.Should().BeTrue();
                Application.MessageLoop.Should().BeFalse();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_ExplicitHealthReadiness_PrecedesUiAndExcludesOfflineDiagnostics(bool ready)
    {
        RunOnSta(() =>
        {
            int uiThread = Environment.CurrentManagedThreadId;
            int activated = 0;
            int checkedReadiness = 0;
            int optionalChecks = 0;
            InvalidOperationException expected = new("Required local readiness failed.");
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    checkedReadiness.Should().Be(1);
                    activated++;

                    return new ApplicationContext();
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddWinFormsHealthDiagnostics()
                        .AddCheck("required-local", () =>
                        {
                            Environment.CurrentManagedThreadId.Should().NotBe(uiThread);
                            SynchronizationContext.Current.Should().BeNull();
                            activated.Should().Be(0);
                            checkedReadiness++;

                            return ready ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
                        }, tags: ["startup"])
                        .AddCheck("offline-diagnostic", () =>
                        {
                            Interlocked.Increment(ref optionalChecks);

                            return HealthCheckResult.Degraded("Optional offline dependency.");
                        }, tags: ["diagnostic"]);
                    services.AddSingleton<IHostedService>(provider => new HealthReadinessService(
                        provider.GetRequiredService<WinFormsHealthDiagnostics>(), expected));
                }))
                .Build();
            application.Lifetime.ApplicationStarted += (_, _) => _ = application.StopAsync();

            if (ready)
            {
                application.Run(TestContext.Current.CancellationToken);
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => application.Run(TestContext.Current.CancellationToken))
                    .Should().BeSameAs(expected);
            }

            activated.Should().Be(ready ? 1 : 0);
            checkedReadiness.Should().Be(1);
            optionalChecks.Should().Be(0);
        });
    }

    [Fact]
    public void Run_HostedLifecycleAndUnusedHealthRegistration_PreserveUiOrdering()
    {
        RunOnSta(() =>
        {
            int uiThread = Environment.CurrentManagedThreadId;
            int unusedChecks = 0;
            List<string> events = [];
            Form form = new();
            WinFormsApplication? application = null;
            IHostBuilder hostBuilder = new HostBuilder().ConfigureServices((_, services) =>
            {
                services.AddWinFormsHealthDiagnostics().AddCheck("unused", () =>
                {
                    Interlocked.Increment(ref unusedChecks);

                    return HealthCheckResult.Unhealthy("Registration must not execute diagnostics.");
                });
                services.AddSingleton<IHostedService>(new RecordingLifecycleService(phase =>
                {
                    Environment.CurrentManagedThreadId.Should().NotBe(uiThread);
                    SynchronizationContext.Current.Should().BeNull();
                    if (phase is "stopping" or "stop" or "stopped")
                    {
                        form.IsDisposed.Should().BeTrue();
                        application!.UiCompletion.IsCompleted.Should().BeTrue();
                    }

                    events.Add(phase);
                }));
            });
            using (application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    events.Add("activate");

                    return new ApplicationContext(form);
                })
                .UseHost(hostBuilder)
                .Build())
            {
                form.Disposed += (_, _) => events.Add("dispose-ui");
                application.Lifetime.ApplicationStarted += (_, _) => _ = application.StopAsync();
                application.Run(TestContext.Current.CancellationToken);
            }

            events.Should().Equal("starting", "start", "started", "activate", "dispose-ui", "stopping", "stop", "stopped");
            unusedChecks.Should().Be(0);
        });
    }

    [Theory]
    [InlineData("10")]
    [InlineData("0")]
    [InlineData("not-an-integer")]
    public void Run_ConfiguredOptions_ValidatesBeforeDeferredUiAndCleansUpFailures(string value)
    {
        RunOnSta(() =>
        {
            RecordingService service = new();
            int activated = 0;
            int validated = 0;
            IHostBuilder hostBuilder = new HostBuilder()
                .ConfigureWinFormsConfiguration(["--hostBuilder:reloadConfigOnChange=false"])
                .UseContentRoot(AppContext.BaseDirectory)
                .UseEnvironment(Environments.Production)
                .ConfigureAppConfiguration(configuration =>
                    configuration.AddInMemoryCollection([new("WinForms14957:Value", value)]))
                .ConfigureServices((context, services) =>
                {
                    services.AddSingleton<IHostedService>(_ => service);
                    services.AddOptions<WinFormsConfigurationTests.ConfigurationOptions>()
                        .Bind(context.Configuration.GetSection("WinForms14957"))
                        .Validate(options =>
                        {
                            activated.Should().Be(0);
                            SynchronizationContext.Current.Should().BeNull();
                            validated++;
                            return options.Value > 0;
                        }, "'WinForms14957:Value' must be greater than zero.")
                        .ValidateOnStart();
                });
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseHost(hostBuilder)
                .UseApplicationContext(() =>
                {
                    validated.Should().Be(1);
                    activated++;
                    return new ApplicationContext();
                })
                .Build();
            application.Lifetime.ApplicationStarted += (_, _) => _ = application.StopAsync();

            if (value == "10")
            {
                application.Run(TestContext.Current.CancellationToken);
                activated.Should().Be(1);
                service.StartCount.Should().Be(1);
            }
            else
            {
                if (value == "0")
                {
                    OptionsValidationException failure = Assert.Throws<OptionsValidationException>(
                        () => application.Run(TestContext.Current.CancellationToken));
                    failure.OptionsType.Should().Be(typeof(WinFormsConfigurationTests.ConfigurationOptions));
                    failure.Failures.Should().Contain("'WinForms14957:Value' must be greater than zero.");
                }
                else
                {
                    Assert.Throws<InvalidOperationException>(() => application.Run(TestContext.Current.CancellationToken))
                        .Message.Should().Contain("WinForms14957:Value");
                }

                activated.Should().Be(0);
                service.StartCount.Should().Be(0);
            }

            service.DisposeCount.Should().Be(1);
            application.UiCompletion.IsCompleted.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(1, true, true)]
    public void Run_RealHost_CoordinatesStopOnceAndPublishesStoppedAfterUiCleanup(
        int source,
        bool concurrentServices,
        bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            RecordingService service = new();
            IHostBuilder hostBuilder = new HostBuilder()
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<IHostedService>(_ => service);
                    services.Configure<HostOptions>(options =>
                    {
                        options.ServicesStopConcurrently = concurrentServices;
                        options.ShutdownTimeout = TimeSpan.Zero;
                    });
                });
            Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(hostBuilder)
                .Build();
            IHost host = application.Host!;
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            host.Services.GetRequiredService<IHost>().Should().BeSameAs(host);
            service.StartCount.Should().Be(0);
            Task? stop = null;
            bool hostStoppedAfterUi = false;
            bool winFormsStoppedAfterHost = false;
            bool userCloseCanceled = false;
            using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() =>
                hostStoppedAfterUi = form.IsDisposed && application.UiCompletion.IsCompleted);
            application.Lifetime.ApplicationStopped += (_, _) =>
                winFormsStoppedAfterHost = lifetime.ApplicationStopped.IsCancellationRequested;
            form.FormClosing += (_, e) =>
            {
                userCloseCanceled = true;
                e.Cancel = true;
            };
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                if (source == 0)
                {
                    stop = application.StopAsync();
                }
                else if (source == 1)
                {
                    stop = Task.Run(() => Task.WhenAll(Enumerable.Range(0, 8)
                        .Select(index => index % 2 == 0
                            ? host.StopAsync(CancellationToken.None)
                            : application.StopAsync())));
                }
                else
                {
                    lifetime.StopApplication();
                }
            });

            application.Run();
            stop?.GetAwaiter().GetResult();

            service.StartCount.Should().Be(1);
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
            hostStoppedAfterUi.Should().BeTrue();
            winFormsStoppedAfterHost.Should().BeTrue();
            userCloseCanceled.Should().BeTrue();
            form.IsDisposed.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Run_FormClose_StopsRealHostOnlyAfterCloseIsAccepted(bool cancelFirstClose, bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            RecordingService service = new();
            Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices((_, services) => services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
            bool cancelClose = cancelFirstClose;
            bool stoppedAfterVeto = false;
            bool hostStoppedAfterUi = false;
            int stopping = 0;
            int closing = 0;
            application.Lifetime.ApplicationStopping += (_, _) => stopping++;
            using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() =>
                hostStoppedAfterUi = form.IsDisposed && application.UiCompletion.IsCompleted);
            form.FormClosing += (_, e) =>
            {
                closing++;
                e.Cancel = cancelClose;
            };
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                form.Close();
                if (cancelFirstClose)
                {
                    stoppedAfterVeto = lifetime.ApplicationStopping.IsCancellationRequested || stopping != 0;
                    cancelClose = false;
                    form.BeginInvoke(form.Close);
                }
            });

            application.Run();

            stoppedAfterVeto.Should().BeFalse();
            closing.Should().Be(cancelFirstClose ? 2 : 1);
            stopping.Should().Be(1);
            hostStoppedAfterUi.Should().BeTrue();
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_BackgroundServiceFailure_RequestsStopAndWaitsForUiCleanup(bool componentManager)
    {
        using AppContextSwitchScope scope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            InvalidOperationException expected = new("Background service failed.");
            TaskCompletionSource releaseFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FailingBackgroundService service = new(releaseFailure.Task, expected);
            Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton<IHostedService>(_ => service);
                    services.Configure<HostOptions>(options =>
                        options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);
                }))
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
            bool hostStoppedAfterUi = false;
            int stopping = 0;
            using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() =>
                hostStoppedAfterUi = form.IsDisposed && application.UiCompletion.IsCompleted);
            application.Lifetime.ApplicationStopping += (_, _) => stopping++;
            form.Shown += (_, _) => form.BeginInvoke(() => releaseFailure.SetResult());

            application.Run();

            service.ExecuteTask!.Exception!.InnerException.Should().BeSameAs(expected);
            stopping.Should().Be(1);
            hostStoppedAfterUi.Should().BeTrue();
            service.StopCount.Should().Be(1);
            service.DisposeCount.Should().Be(1);
        });
    }

    [Fact]
    public void HostStopAsync_CanceledWait_DoesNotReleaseUiBarrier()
    {
        RunOnSta(() =>
        {
            RecordingService service = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() => new ApplicationContext())
                .UseHost(new HostBuilder().ConfigureServices((_, services) => services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
            bool stoppedWhileUiActive = false;
            Task? canceledWait = null;
            application.Lifetime.ApplicationStarted += (_, _) =>
            {
                canceledWait = application.Host.StopAsync(new CancellationToken(canceled: true));
                stoppedWhileUiActive = lifetime.ApplicationStopped.IsCancellationRequested;
            };

            application.Run();

            Assert.ThrowsAny<OperationCanceledException>(() => canceledWait!.GetAwaiter().GetResult());
            stoppedWhileUiActive.Should().BeFalse();
            lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
            service.StopCount.Should().Be(1);
        });
    }

    [Fact]
    public void HostedStopBarrier_CanceledToken_WaitsForUiNotTotalCompletion()
    {
        RunOnSta(() =>
        {
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() => new ApplicationContext())
                .UseHost(new HostBuilder())
                .Build();
            WinFormsHostStopBarrier barrier = application.Host!.Services
                .GetServices<IHostedService>()
                .OfType<WinFormsHostStopBarrier>()
                .Single();

            Task stop = barrier.StopAsync(new CancellationToken(canceled: true));
            stop.IsCompleted.Should().BeFalse();
            application.Run();
            stop.GetAwaiter().GetResult();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostStopAsync_BeforeRun_CompletesAfterRunOrDisposeWithoutActivatingUi(bool dispose)
    {
        RunOnSta(() =>
        {
            int activated = 0;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    activated++;
                    return new ApplicationContext();
                })
                .UseHost(new HostBuilder())
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();

            Task stop = application.Host.StopAsync(CancellationToken.None);
            stop.IsCompleted.Should().BeFalse();
            if (dispose)
            {
                application.Dispose();
            }
            else
            {
                application.Run();
            }

            stop.GetAwaiter().GetResult();
            activated.Should().Be(0);
            lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_ReentrantDisposal_WaitsForUiCleanupBeforeHostShutdown(bool reenterThroughHost)
    {
        RunOnSta(() =>
        {
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder())
                .Build();
            IHost host = application.Host!;
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            bool uiCleanupFinished = false;
            bool hostStoppedAfterUiCleanup = false;
            bool completionSignaledInsideCallback = false;
            using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() =>
                hostStoppedAfterUiCleanup = uiCleanupFinished);

            Task stop = host.StopAsync(CancellationToken.None);
            form.Disposed += (_, _) =>
            {
                if (reenterThroughHost)
                {
                    host.Dispose();
                }
                else
                {
                    application.Dispose();
                }

                completionSignaledInsideCallback = application.UiCompletion.IsCompleted || stop.IsCompleted;
                Assert.Throws<ObjectDisposedException>(() => application.Run(TestContext.Current.CancellationToken));
                uiCleanupFinished = true;
            };

            application.Dispose();
            stop.GetAwaiter().GetResult();

            form.IsDisposed.Should().BeTrue();
            completionSignaledInsideCallback.Should().BeFalse();
            lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
            hostStoppedAfterUiCleanup.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_RealHostFailure_PreservesFailureAndDisposesOwnedResources(bool startupFailure)
    {
        RunOnSta(() =>
        {
            InvalidOperationException expected = new("Host service failed.");
            RecordingService service = new()
            {
                StartFailure = startupFailure ? expected : null,
                StopFailure = startupFailure ? null : expected
            };
            int activated = 0;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    activated++;
                    return new ApplicationContext();
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) => services.AddSingleton<IHostedService>(_ => service)))
                .Build();
            application.Lifetime.ApplicationStarted += (_, _) => _ = application.StopAsync();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
            bool stoppedAfterUi = false;
            using CancellationTokenRegistration registration = lifetime.ApplicationStopped.Register(() =>
                stoppedAfterUi = application.UiCompletion.IsCompleted);

            Assert.Throws<InvalidOperationException>(() => application.Run(TestContext.Current.CancellationToken))
                .Should().BeSameAs(expected);

            activated.Should().Be(startupFailure ? 0 : 1);
            stoppedAfterUi.Should().BeTrue();
            service.DisposeCount.Should().Be(1);
        });
    }

    [Fact]
    public void Host_StartBeforeRunIsRejectedAndUnrunDisposalDoesNotRaiseWinFormsEvents()
    {
        RunOnSta(() =>
        {
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder())
                .Build();
            int stopped = 0;
            application.Lifetime.ApplicationStopped += (_, _) => stopped++;

            Assert.Throws<InvalidOperationException>(() => application.Host!.StartAsync(CancellationToken.None).GetAwaiter().GetResult());
            application.Host!.Dispose();

            form.IsDisposed.Should().BeTrue();
            stopped.Should().Be(0);
            application.Host.Dispose();
        });
    }

    [Fact]
    public void Run_HostStopDuringStartup_CancelsStartupAndDoesNotActivateUi()
    {
        RunOnSta(() =>
        {
            Task? hostStop = null;
            int activated = 0;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() =>
                {
                    activated++;
                    return new ApplicationContext();
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                    services.AddSingleton<IHostedService>(provider => new StartupStoppingService(
                        provider.GetRequiredService<IHost>(), stop => hostStop = stop))))
                .Build();
            int stopped = 0;
            application.Lifetime.ApplicationStopped += (_, _) => stopped++;

            application.Run();
            hostStop!.GetAwaiter().GetResult();

            activated.Should().Be(0);
            stopped.Should().Be(1);
        });
    }

    [Fact]
    public void Run_HostStopDuringStartup_PreservesUnrelatedCancellationAfterCleanup()
    {
        RunOnSta(() =>
        {
            OperationCanceledException expected = new(new CancellationToken(canceled: true));
            Task? hostStop = null;
            using Form form = new();
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(new HostBuilder().ConfigureServices(services =>
                    services.AddSingleton<IHostedService>(provider => new StartupStoppingService(
                        provider.GetRequiredService<IHost>(), stop => hostStop = stop, expected))))
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();
            int started = 0;
            int stopped = 0;
            application.Lifetime.ApplicationStarted += (_, _) => started++;
            application.Lifetime.ApplicationStopped += (_, _) => stopped++;

            Assert.Throws<OperationCanceledException>(() => application.Run(TestContext.Current.CancellationToken))
                .Should().BeSameAs(expected);
            hostStop!.GetAwaiter().GetResult();

            started.Should().Be(0);
            form.IsDisposed.Should().BeTrue();
            lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
            stopped.Should().Be(1);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UseHost_ConfigureContainerCannotReplaceTrackedLifetime(bool replaceLifetime)
    {
        RunOnSta(() =>
        {
            using Form form = new();
            bool waitedForStart = false;
            CallbackHostLifetime configuredLifetime = new(token =>
            {
                waitedForStart = true;
                return Task.CompletedTask;
            });
            HostBuilder hostBuilder = new();
            hostBuilder.ConfigureServices(services => services.AddSingleton<IHostLifetime>(configuredLifetime));
            hostBuilder.ConfigureContainer<IServiceCollection>((_, services) =>
            {
                if (replaceLifetime)
                {
                    services.AddSingleton<IHostLifetime>(new CallbackHostLifetime(_ => Task.CompletedTask));
                }
            });
            WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
                .UseStartupForm(form)
                .UseHost(hostBuilder);

            if (replaceLifetime)
            {
                Assert.Throws<InvalidOperationException>(() => builder.Build())
                    .Message.Should().Be(SR.WinFormsApplication_UnsupportedHostBuilder);
                form.IsDisposed.Should().BeFalse();
                waitedForStart.Should().BeFalse();
            }
            else
            {
                using WinFormsApplication application = builder.Build();
                form.Shown += (_, _) => form.BeginInvoke(() => form.Close());
                application.Run(TestContext.Current.CancellationToken);
                waitedForStart.Should().BeTrue();
                form.IsDisposed.Should().BeTrue();
            }
        });
    }

    [Fact]
    public async Task StartupCancellation_PreservesTimeoutAfterShutdownObservation()
    {
        using CancellationTokenSource shutdown = new();
        using CancellationTokenSource forwardedShutdown = new();
        using CancellationTokenSource timeout = new();
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(forwardedShutdown.Token, timeout.Token);
        using ManualResetEventSlim shutdownObserved = new();
        using ManualResetEventSlim releaseShutdown = new();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan wait = TimeSpan.FromSeconds(10);
        using CancellationTokenRegistration pauseBeforeLink = forwardedShutdown.Token.Register(() =>
        {
            shutdownObserved.Set();
            releaseShutdown.Wait(wait, cancellationToken).Should().BeTrue();
        });

        WinFormsApplicationHost.StartupCancellation startup = new();
        startup.Configure(forwardedShutdown, shutdown.Token, CancellationToken.None);
        // Pause shutdown forwarding after it has observed the request but before it reaches the link.
        startup.Observe(linked.Token);
        Task stop = shutdown.CancelAsync();
        try
        {
            shutdownObserved.Wait(wait, cancellationToken).Should().BeTrue();
            linked.IsCancellationRequested.Should().BeFalse();
            timeout.Cancel();

            linked.IsCancellationRequested.Should().BeTrue();
            startup.WasCanceledByShutdown(linked.Token).Should().BeFalse();
        }
        finally
        {
            releaseShutdown.Set();
            await stop;
            startup.StopObserving();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Run_HostLifetimeStartup_DistinguishesShutdownFromTimeout(bool timeout, bool finiteTimeout)
    {
        RunOnSta(() =>
        {
            OperationCanceledException? startupTimeout = null;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseApplicationContext(() => throw new InvalidOperationException("Startup must skip UI."))
                .UseHost(new HostBuilder().ConfigureServices(services =>
                {
                    if (finiteTimeout)
                    {
                        services.Configure<HostOptions>(options =>
                            options.StartupTimeout = timeout ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30));
                    }

                    services.AddSingleton<IHostLifetime>(provider => new CallbackHostLifetime(async token =>
                    {
                        if (!timeout)
                        {
                            provider.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                        }

                        try
                        {
                            await Task.Delay(Timeout.Infinite, token);
                        }
                        catch (OperationCanceledException exception) when (timeout)
                        {
                            startupTimeout = exception;
                            _ = provider.GetRequiredService<IHost>().StopAsync(CancellationToken.None);
                            throw;
                        }
                    }));
                }))
                .Build();
            var lifetime = application.Host!.Services.GetRequiredService<IHostApplicationLifetime>();

            if (timeout)
            {
                Assert.ThrowsAny<OperationCanceledException>(() => application.Run(TestContext.Current.CancellationToken))
                    .Should().BeSameAs(startupTimeout);
            }
            else
            {
                application.Run(TestContext.Current.CancellationToken);
            }

            lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
        });
    }

    [Fact]
    public void UseHost_ValidatesSelectionAndDoesNotTransferFormOnHostBuildFailure()
    {
        RunOnSta(() =>
        {
            using Form form = new();
            WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder().UseStartupForm(form);
            Assert.Throws<ArgumentNullException>(() => builder.UseHost(null!));
            InvalidOperationException expected = new("Build failed.");
            builder.UseHost(new HostBuilder().ConfigureServices((_, _) => throw expected));
            Assert.Throws<InvalidOperationException>(() => builder.UseHost(new HostBuilder()));

            Assert.Throws<InvalidOperationException>(() => builder.Build()).Should().BeSameAs(expected);

            form.IsDisposed.Should().BeFalse();
            Assert.Throws<InvalidOperationException>(() => builder.Build());
        });
    }

    /// <summary>
    ///  Applies an explicit application-owned local readiness policy before startup UI activation.
    /// </summary>
    private sealed class HealthReadinessService(
        WinFormsHealthDiagnostics diagnostics, Exception failure) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            HealthReport report = await diagnostics.CheckHealthAsync(
                registration => registration.Tags.Contains("startup"), cancellationToken);
            if (report.Entries.Count == 0 || report.Status != HealthStatus.Healthy)
            {
                throw failure;
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    /// <summary>
    ///  Records the real host's lifecycle callbacks without installing another lifetime mechanism.
    /// </summary>
    private sealed class RecordingLifecycleService(Action<string> record) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken)
            => Record("starting");

        public Task StartAsync(CancellationToken cancellationToken)
            => Record("start");

        public Task StartedAsync(CancellationToken cancellationToken)
            => Record("started");

        public Task StoppingAsync(CancellationToken cancellationToken)
            => Record("stopping");

        public Task StopAsync(CancellationToken cancellationToken)
            => Record("stop");

        public Task StoppedAsync(CancellationToken cancellationToken)
            => Record("stopped");

        private Task Record(string phase)
        {
            record(phase);

            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///  Exercises the initialization prototype's explicit standard-context restriction.
    /// </summary>
    private sealed class CustomInitializationContext : ApplicationContext
    {
    }

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue("the caller-owned STA must finish shutdown");
        failure?.Throw();
    }

    /// <summary>
    ///  Fails only after dispatched UI work releases the background operation.
    /// </summary>
    private sealed class FailingBackgroundService(Task releaseFailure, Exception failure) : BackgroundService
    {
        internal int StopCount { get; private set; }
        internal int DisposeCount { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await releaseFailure.WaitAsync(stoppingToken);
            throw failure;
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            return base.StopAsync(cancellationToken);
        }

        public override void Dispose()
        {
            DisposeCount++;
            base.Dispose();
        }
    }

    /// <summary>
    ///  Requests host shutdown during startup and cooperatively waits for startup cancellation.
    /// </summary>
    private sealed class StartupStoppingService(
        IHost host, Action<Task> observeStop, OperationCanceledException? startupFailure = null) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            observeStop(host.StopAsync(CancellationToken.None));
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (startupFailure is not null)
            {
                throw startupFailure;
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    /// <summary>
    ///  Exercises cancellation before Generic Host enters hosted-service startup.
    /// </summary>
    private sealed class CallbackHostLifetime(Func<CancellationToken, Task> waitForStart) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => waitForStart(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    ///  Records actual hosted-service callbacks and optionally fails startup or shutdown.
    /// </summary>
    private sealed class RecordingService : IHostedService, IDisposable
    {
        internal int StartCount { get; private set; }
        internal int StopCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal Exception? StartFailure { get; init; }
        internal Exception? StopFailure { get; init; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            if (StartFailure is not null)
            {
                throw StartFailure;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            if (StopFailure is not null)
            {
                throw StopFailure;
            }

            return Task.CompletedTask;
        }

        public void Dispose() => DisposeCount++;
    }
}
