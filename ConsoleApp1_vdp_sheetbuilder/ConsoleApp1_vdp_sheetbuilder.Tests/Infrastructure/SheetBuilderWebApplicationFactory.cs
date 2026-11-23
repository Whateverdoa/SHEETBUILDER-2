using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;

public sealed class SheetBuilderWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _webRoot;
    private readonly string _dbPath;
    private readonly IDictionary<string, string?> _settings;

    public SheetBuilderWebApplicationFactory(IDictionary<string, string?>? settings = null)
    {
        _webRoot = Path.Combine(Path.GetTempPath(), "sheetbuilder-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_webRoot);
        _dbPath = Path.Combine(_webRoot + "-db", "sheetbuilder.db");
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public string WebRootPath => _webRoot;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("IntegrationTest");
        builder.UseSetting(WebHostDefaults.WebRootKey, _webRoot);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var overrides = new Dictionary<string, string?>
            {
                ["FileStorage:Directory"] = "uploads",
                ["UploadReliability:EnforceProgressForLarge"] = "false",
                ["UploadReliability:LargeFileThresholdMb"] = "500",
                ["Database:Path"] = _dbPath
            };
            foreach (var (key, value) in _settings) overrides[key] = value;

            config.AddInMemoryCollection(overrides);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
        {
            try
            {
                if (Directory.Exists(_webRoot))
                {
                    Directory.Delete(_webRoot, recursive: true);
                }
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                var dbDir = Path.GetDirectoryName(_dbPath)!;
                if (Directory.Exists(dbDir))
                {
                    Directory.Delete(dbDir, recursive: true);
                }
            }
            catch
            {
                // best effort cleanup
            }
        }
    }
}
