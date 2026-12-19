using Hms.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Hms.Api.Services;

/// <summary>Periodically sends a lightweight query over the application's Azure SQL connection.</summary>
public sealed class DatabaseKeepAliveService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<DatabaseKeepAliveService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(configuration.GetValue("DatabaseKeepAlive:IntervalMinutes", 5));
        using var timer = new PeriodicTimer(interval);

        try
        {
            do
            {
                await PingAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // App Service is stopping this instance.
        }
    }

    private async Task PingAsync(CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<HotelDatabase>();
            await database.Database.ExecuteSqlRawAsync("SELECT 1", timeout.Token);
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "Azure SQL keep-alive query failed. The service will retry at the next interval.");
        }
    }
}
