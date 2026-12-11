using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;

public sealed class SheetBuilderWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _webRoot;
    private readonly string _dbPath;
    private readonly string _storage;
    private readonly IDictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _services;

    public SheetBuilderWebApplicationFactory(IDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? services = null)
    {
        _services = services;
        _webRoot = Path.Combine(Path.GetTempPath(), "sheetbuilder-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_webRoot);
        _dbPath = Path.Combine(_webRoot + "-db", "sheetbuilder.db");
        _storage = _webRoot + "-files";
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public string WebRootPath => _webRoot;

    /// <summary>Non-public job file storage (uploads and outputs) of this app instance.</summary>
    public string StoragePath => _storage;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("IntegrationTest");
        builder.UseSetting(WebHostDefaults.WebRootKey, _webRoot);
        // Program.cs reads Database:Path while building, before ConfigureAppConfiguration overrides apply; a host
        // setting is visible then. Without it every test app shared the project's Data/sheetbuilder.db.
        builder.UseSetting("Database:Path", _dbPath);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var overrides = new Dictionary<string, string?>
            {
                ["FileStorage:Directory"] = _storage,
                // never scan the real Cerm share from tests; tests that need one set their own root
                ["Verification:CermRoot"] = _webRoot + "-cerm",
                ["UploadReliability:EnforceProgressForLarge"] = "false",
                ["UploadReliability:LargeFileThresholdMb"] = "500",
                ["Database:Path"] = _dbPath,
                // Shadow is the code default (decision D-B); tests that do not ask for it keep Enforce
                ["Verification:Policy"] = "Enforce"
            };
            foreach (var (key, value) in _settings) overrides[key] = value;

            config.AddInMemoryCollection(overrides);
        });
        if (_services != null)
        {
            builder.ConfigureTestServices(_services);
        }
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
                if (Directory.Exists(_storage))
                {
                    Directory.Delete(_storage, recursive: true);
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
