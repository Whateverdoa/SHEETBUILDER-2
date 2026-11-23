using ConsoleApp1_vdp_sheetbuilder.Data;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class JobVerificationStoreTests : IDisposable
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), "vs_" + Guid.NewGuid().ToString("N") + ".db");
    private readonly ServiceProvider _sp;

    public JobVerificationStoreTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SheetBuilderDbContext>(o => o.UseSqlite($"Data Source={_dbFile}"));
        services.AddScoped<IJobVerificationStore, JobVerificationStore>();
        _sp = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _sp.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbFile); } catch { }
    }

    private static VerificationReport Report(VerificationOutcome outcome = VerificationOutcome.Blocked) => new(
        outcome, "headline", VerificationMode.Quick, 100, 200, 20,
        new[]
        {
            new LaneFinding(1, 10, 2, 1, 3, 0, "Kolom_1", "s1"),
            new LaneFinding(2, 5, 1, 4, 1, 2, null, "s2"),
        },
        new[] { new RowProblem(1, 1, "123", "124", "wrong") });

    private async Task<IServiceScope> InitScope()
    {
        await DatabaseInitializer.InitializeAsync(_sp);
        return _sp.CreateScope();
    }

    [Fact]
    public async Task Initializer_AddsTableToExistingDatabase()
    {
        using (var c = new SqliteConnection($"Data Source={_dbFile}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE \"JobHistory\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_JobHistory\" PRIMARY KEY AUTOINCREMENT, \"JobId\" TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }

        await DatabaseInitializer.InitializeAsync(_sp);
        await DatabaseInitializer.InitializeAsync(_sp); // idempotent

        using (var c = new SqliteConnection($"Data Source={_dbFile}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'JobVerification'";
            Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        }

        using var scope = _sp.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", Report());
        Assert.NotNull(await store.GetByJobAsync("j1"));
    }

    [Fact]
    public async Task Save_ThenGetByOutputFile()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", "/cerm/a.csv", "out.pdf", Report());

        var e = await store.GetByOutputFileAsync("out.pdf");
        Assert.NotNull(e);
        Assert.Equal("j1", e!.JobId);
        Assert.Equal("/cerm/a.csv", e.CsvPath);
        Assert.Equal("Blocked", e.Outcome);
        Assert.Equal("Quick", e.Mode);
        Assert.Equal(100, e.CsvRows);
        Assert.Equal(200, e.PdfPages);
        Assert.Equal(20, e.RowsChecked);
        Assert.Equal(15, e.BarcodesOk);
        Assert.Equal(3, e.BarcodesWrong);
        Assert.Equal(5, e.BarcodesNotRead);
        Assert.Equal(4, e.TextWrong);
        Assert.Contains("\"outcome\":\"Blocked\"", e.ReportJson);
        Assert.Null(await store.GetByOutputFileAsync("nope.pdf"));
    }

    [Fact]
    public async Task Save_UpsertsByJobId()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "a.pdf", Report(VerificationOutcome.Blocked));
        await store.SaveAsync("j1", null, "b.pdf", Report(VerificationOutcome.Passed));

        var e = await store.GetByJobAsync("j1");
        Assert.Equal("Passed", e!.Outcome);
        Assert.Equal("b.pdf", e.OutputFileName);
        Assert.Null(await store.GetByOutputFileAsync("a.pdf"));
    }

    [Fact]
    public async Task Override_RequiresTenCharacters()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", Report());

        Assert.False(await store.OverrideAsync("j1", "123456789"));
        Assert.False(await store.OverrideAsync("j1", "   short   "));
        var e = await store.GetByJobAsync("j1");
        Assert.Null(e!.OverrideReason);
        Assert.Null(e.OverrideAt);
    }

    [Fact]
    public async Task Override_StoresReasonAndUtcTime()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", Report());

        var before = DateTime.UtcNow.AddSeconds(-1);
        Assert.True(await store.OverrideAsync("j1", "  customer approved by phone  "));
        var e = await store.GetByJobAsync("j1");
        Assert.Equal("customer approved by phone", e!.OverrideReason);
        Assert.InRange(e.OverrideAt!.Value, before, DateTime.UtcNow.AddSeconds(1));

        Assert.False(await store.OverrideAsync("j1", "second override attempt"));
        Assert.Equal("customer approved by phone", (await store.GetByJobAsync("j1"))!.OverrideReason);
    }

    [Fact]
    public async Task Override_OnlyWhenBlocked_AndJobMustExist()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", Report(VerificationOutcome.Passed));

        Assert.False(await store.OverrideAsync("j1", "a long enough reason"));
        Assert.False(await store.OverrideAsync("missing", "a long enough reason"));
    }

    [Fact]
    public async Task Override_Concurrent_ExactlyOneWins()
    {
        using (var scope = await InitScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            for (var i = 0; i < 20; i++) await store.SaveAsync($"j{i}", null, "out.pdf", Report());
        }

        for (var i = 0; i < 20; i++)
        {
            var job = $"j{i}";
            using var a = _sp.CreateScope();
            using var b = _sp.CreateScope();
            var storeA = a.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            var storeB = b.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            var start = new TaskCompletionSource();
            var ta = Task.Run(async () => { await start.Task; return await storeA.OverrideAsync(job, "reason from operator A"); });
            var tb = Task.Run(async () => { await start.Task; return await storeB.OverrideAsync(job, "reason from operator B"); });
            start.SetResult();
            var results = await Task.WhenAll(ta, tb);

            Assert.Equal(1, results.Count(r => r));
            using var check = _sp.CreateScope();
            var stored = await check.ServiceProvider.GetRequiredService<IJobVerificationStore>().GetByJobAsync(job);
            Assert.Equal(results[0] ? "reason from operator A" : "reason from operator B", stored!.OverrideReason);
        }
    }
}
