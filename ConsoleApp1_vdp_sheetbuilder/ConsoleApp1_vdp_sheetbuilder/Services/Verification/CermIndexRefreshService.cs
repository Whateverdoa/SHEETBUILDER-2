namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>Refreshes the Cerm job-folder index at startup and every 10 minutes. Failures are logged, never thrown.</summary>
public sealed class CermIndexRefreshService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly CermJobIndex _index;
    private readonly ILogger<CermIndexRefreshService> _logger;

    public CermIndexRefreshService(CermJobIndex index, ILogger<CermIndexRefreshService> logger)
    {
        _index = index;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // never hold up application startup
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _index.RefreshAsync(stoppingToken);
                if (_index.RootAvailable == false)
                {
                    _logger.LogWarning("Cerm job index: root folder not available");
                }
                else
                {
                    _logger.LogInformation("Cerm job index refreshed");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cerm job index refresh failed");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
