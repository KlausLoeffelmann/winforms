// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Hosting;

namespace WinFormsApplicationBuilder.CSharp;

/// <summary>
///  Requests host shutdown from background work without blocking UI dispatch.
/// </summary>
internal sealed class SampleWorker(IHostApplicationLifetime lifetime, Task uiReady, bool smoke) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Console.WriteLine("Background service started");
        try
        {
            await uiReady.WaitAsync(stoppingToken).ConfigureAwait(false);
            if (!smoke)
            {
                for (int update = 1; update <= 5; update++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                    Console.WriteLine($"Background update: {update}");
                }
            }
        }
        catch (OperationCanceledException exception) when (
            stoppingToken.IsCancellationRequested && exception.CancellationToken == stoppingToken)
        {
            Console.WriteLine("Background work canceled during shutdown");
            return;
        }

        Console.WriteLine("Background requesting shutdown");
        lifetime.StopApplication();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        Console.WriteLine("Background service stopped");
    }
}
