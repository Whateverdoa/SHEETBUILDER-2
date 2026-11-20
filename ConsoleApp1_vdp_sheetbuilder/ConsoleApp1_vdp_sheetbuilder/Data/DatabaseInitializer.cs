using Microsoft.EntityFrameworkCore;

namespace ConsoleApp1_vdp_sheetbuilder.Data;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<SheetBuilderDbContext>>();

        try
        {
            // Ensure the Data directory exists
            var dbPath = db.Database.GetConnectionString();
            if (!string.IsNullOrEmpty(dbPath))
            {
                var dataSourceMatch = System.Text.RegularExpressions.Regex.Match(dbPath, @"Data Source=(.+?)(?:;|$)");
                if (dataSourceMatch.Success)
                {
                    var filePath = dataSourceMatch.Groups[1].Value;
                    var directory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                }
            }

            await db.Database.EnsureCreatedAsync();
            logger.LogInformation("Database initialized successfully");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error initializing database");
            throw;
        }
    }
}
