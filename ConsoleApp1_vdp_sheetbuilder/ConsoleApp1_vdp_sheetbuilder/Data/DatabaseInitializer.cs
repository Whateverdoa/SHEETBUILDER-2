using Microsoft.EntityFrameworkCore;

namespace ConsoleApp1_vdp_sheetbuilder.Data;

public static class DatabaseInitializer
{
    private const string JobVerificationDdl = @"
CREATE TABLE IF NOT EXISTS ""JobVerification"" (
    ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_JobVerification"" PRIMARY KEY AUTOINCREMENT,
    ""JobId"" TEXT NOT NULL,
    ""OutputFileName"" TEXT NOT NULL,
    ""Mode"" TEXT NOT NULL,
    ""CsvPath"" TEXT NULL,
    ""CsvRows"" INTEGER NOT NULL,
    ""PdfPages"" INTEGER NOT NULL,
    ""RowsChecked"" INTEGER NOT NULL,
    ""BarcodesOk"" INTEGER NOT NULL,
    ""BarcodesWrong"" INTEGER NOT NULL,
    ""BarcodesNotRead"" INTEGER NOT NULL,
    ""TextWrong"" INTEGER NOT NULL,
    ""Outcome"" TEXT NOT NULL,
    ""ReportJson"" TEXT NOT NULL,
    ""OverrideReason"" TEXT NULL,
    ""OverrideAt"" TEXT NULL,
    ""CreatedAt"" TEXT NOT NULL
)";

    private const string FixedBarcodeConfirmationDdl = @"
CREATE TABLE IF NOT EXISTS ""FixedBarcodeConfirmation"" (
    ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_FixedBarcodeConfirmation"" PRIMARY KEY AUTOINCREMENT,
    ""Scope"" TEXT NOT NULL COLLATE NOCASE,
    ""Symbology"" TEXT NOT NULL,
    ""Value"" TEXT NOT NULL,
    ""ConfirmedBy"" TEXT NOT NULL,
    ""Reason"" TEXT NOT NULL,
    ""JobId"" TEXT NOT NULL,
    ""CsvPath"" TEXT NULL,
    ""ConfirmedAt"" TEXT NOT NULL
)";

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

            // EnsureCreated does not add tables to an existing database, so create JobVerification explicitly.
            // Must match the EF model (SheetBuilderDbContext / JobVerificationEntity).
            await db.Database.ExecuteSqlRawAsync(JobVerificationDdl);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_JobVerification_JobId\" ON \"JobVerification\" (\"JobId\")");
            await db.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS \"IX_JobVerification_OutputFileName\" ON \"JobVerification\" (\"OutputFileName\")");

            // Likewise FixedBarcodeConfirmation (FixedBarcodeConfirmationEntity); Scope compares case-insensitively.
            await db.Database.ExecuteSqlRawAsync(FixedBarcodeConfirmationDdl);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_FixedBarcodeConfirmation_Scope_Symbology_Value\" " +
                "ON \"FixedBarcodeConfirmation\" (\"Scope\", \"Symbology\", \"Value\")");
            logger.LogInformation("Database initialized successfully");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error initializing database");
            throw;
        }
    }
}
