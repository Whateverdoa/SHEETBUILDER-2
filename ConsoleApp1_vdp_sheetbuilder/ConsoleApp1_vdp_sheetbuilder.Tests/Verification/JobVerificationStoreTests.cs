using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    // ---- fixed-barcode confirmations ----

    private const string Scope = "Weber/40x25";
    private const string FixedMessage =
        "extra barcode found in lanes 1–2: CODE_128 'ORD5001', same on every label — is this fixed artwork?";
    private const string ReleasedHeadline = "Passed: 20 rows checked, all barcodes and printed numbers match the CSV";

    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static VerificationReport FixedReport(bool otherBlocking = false, params string[] values)
    {
        if (values.Length == 0) values = new[] { "ORD5001" };
        return Report(VerificationOutcome.Blocked) with
        {
            FixedBarcodes = values.Select(v => new FixedBarcodeFinding("CODE_128", v, new[] { 1, 2 }, 20, null, null,
                FixedMessage.Replace("ORD5001", v))).ToList(),
            StaticBarcodes = values,
            OutcomeIfFixedConfirmed = otherBlocking ? null : VerificationOutcome.Passed,
            HeadlineIfFixedConfirmed = otherBlocking ? null : ReleasedHeadline,
        };
    }

    private static VerificationReport Stored(Data.Entities.JobVerificationEntity e) =>
        JsonSerializer.Deserialize<VerificationReport>(e.ReportJson, ReportJson)!;

    // ConfirmedAt is UTC (unspecified once read back from SQLite); the note shows the server's local day.
    private static string Note(string name, DateTime at, string value = "ORD5001") =>
        $"fixed barcode CODE_128 '{value}' confirmed by {name} on " +
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), TimeZoneInfo.Local)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<long> ConfirmationRows()
    {
        using var c = new SqliteConnection($"Data Source={_dbFile}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM \"FixedBarcodeConfirmation\"";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task Initializer_AddsConfirmationTableToExistingDatabase()
    {
        // The production shape: JobHistory and JobVerification exist, the confirmation table does not.
        using (var c = new SqliteConnection($"Data Source={_dbFile}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE \"JobHistory\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_JobHistory\" PRIMARY KEY AUTOINCREMENT, \"JobId\" TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }
        await DatabaseInitializer.InitializeAsync(_sp); // adds JobVerification only on the old code
        using (var c = new SqliteConnection($"Data Source={_dbFile}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE IF EXISTS \"FixedBarcodeConfirmation\"";
            cmd.ExecuteNonQuery();
        }

        await DatabaseInitializer.InitializeAsync(_sp);
        await DatabaseInitializer.InitializeAsync(_sp); // idempotent

        using (var c = new SqliteConnection($"Data Source={_dbFile}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'FixedBarcodeConfirmation'";
            Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
            cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = 'IX_FixedBarcodeConfirmation_Scope_Symbology_Value'";
            var indexSql = (string)cmd.ExecuteScalar()!;
            Assert.Contains("UNIQUE", indexSql);
        }

        using var scope = _sp.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", FixedReport());
        var result = await store.ConfirmFixedBarcodesAsync("j1", Scope, "Mike", "fixed artwork on every label");
        Assert.Equal(ConfirmFixedStatus.Released, result.Status);
        Assert.Single(await store.GetApprovalsAsync(Scope));
    }

    [Fact]
    public async Task Confirm_OnlyFixedBlocking_ReleasesAtomically()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", "/cerm/Weber/40x25/1/x.csv", "out.pdf", FixedReport());

        var before = DateTime.UtcNow.AddSeconds(-1);
        var result = await store.ConfirmFixedBarcodesAsync("j1", Scope, "  Mike  ", "  fixed artwork on every label  ");

        Assert.Equal(ConfirmFixedStatus.Released, result.Status);
        var e = await store.GetByJobAsync("j1");
        Assert.Equal("Passed", e!.Outcome);
        Assert.Null(e.OverrideAt);
        var report = Stored(e);
        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal(ReleasedHeadline, report.Headline);
        Assert.Null(report.OutcomeIfFixedConfirmed);
        Assert.Null(report.HeadlineIfFixedConfirmed);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal("Mike", finding.ConfirmedBy);
        Assert.InRange(finding.ConfirmedAt!.Value, before, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(Note("Mike", finding.ConfirmedAt.Value), finding.Message);
        Assert.Equal(new[] { Note("Mike", finding.ConfirmedAt.Value) }, report.Notes);
        Assert.Equal(report, result.Report, new ReportComparer());

        var approval = Assert.Single(await store.GetApprovalsAsync(Scope));
        Assert.Equal(("CODE_128", "ORD5001", "Mike"), (approval.Symbology, approval.Value, approval.ConfirmedBy));

        using var c = new SqliteConnection($"Data Source={_dbFile}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT \"Scope\", \"Symbology\", \"Value\", \"ConfirmedBy\", \"Reason\", \"JobId\", \"CsvPath\" FROM \"FixedBarcodeConfirmation\"";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(Scope, r.GetString(0));
        Assert.Equal("CODE_128", r.GetString(1));
        Assert.Equal("ORD5001", r.GetString(2));
        Assert.Equal("Mike", r.GetString(3));
        Assert.Equal("fixed artwork on every label", r.GetString(4));
        Assert.Equal("j1", r.GetString(5));
        Assert.Equal("/cerm/Weber/40x25/1/x.csv", r.GetString(6));
        Assert.False(r.Read());
    }

    private sealed class ReportComparer : IEqualityComparer<VerificationReport?>
    {
        public bool Equals(VerificationReport? a, VerificationReport? b) =>
            JsonSerializer.Serialize(a, ReportJson) == JsonSerializer.Serialize(b, ReportJson);
        public int GetHashCode(VerificationReport? r) => 0;
    }

    [Fact]
    public async Task Confirm_WithOtherBlockingReasons_StoresButStaysBlocked()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", FixedReport(otherBlocking: true));

        var result = await store.ConfirmFixedBarcodesAsync("j1", Scope, "Mike", "fixed artwork on every label");

        Assert.Equal(ConfirmFixedStatus.ConfirmedStillBlocked, result.Status);
        var e = await store.GetByJobAsync("j1");
        Assert.Equal("Blocked", e!.Outcome);
        Assert.Null(e.OverrideAt);
        var report = Stored(e);
        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("headline", report.Headline);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal("Mike", finding.ConfirmedBy);
        Assert.Contains(Note("Mike", finding.ConfirmedAt!.Value), report.Notes);
        Assert.Equal(1L, await ConfirmationRows());

        // nothing left to confirm; the job still needs an override
        Assert.Equal(ConfirmFixedStatus.NothingToConfirm,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "Anna", "second confirmation try")).Status);
        Assert.True(await store.OverrideAsync("j1", "customer approved by phone"));
    }

    [Fact]
    public async Task Confirm_StillBlocked_HeadlineDropsTheFixedQuestion()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        const string others = "Blocked: lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2";
        await store.SaveAsync("j1", null, "out.pdf", FixedReport(otherBlocking: true) with
        {
            Headline = $"{others}; {FixedMessage}",
            HeadlineWithoutFixed = others,
        });

        var result = await store.ConfirmFixedBarcodesAsync("j1", Scope, "Mike", "fixed artwork on every label");

        Assert.Equal(ConfirmFixedStatus.ConfirmedStillBlocked, result.Status);
        var report = Stored((await store.GetByJobAsync("j1"))!);
        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(others, report.Headline);
        Assert.Null(report.HeadlineWithoutFixed);
        Assert.Equal(others, result.Report!.Headline);
    }

    [Fact]
    public async Task Confirm_ShortNameOrReason_Invalid_NothingStored()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "out.pdf", FixedReport());

        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "M", "fixed artwork on every label")).Status);
        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "  M  ", "fixed artwork on every label")).Status);
        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "Mike", "123456789")).Status);
        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "Mike", "  12345678  ")).Status);
        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", "  ", "Mike", "fixed artwork on every label")).Status);

        Assert.Equal(0L, await ConfirmationRows());
        Assert.Equal("Blocked", (await store.GetByJobAsync("j1"))!.Outcome);
    }

    [Fact]
    public async Task Confirm_NotBlocked_Overridden_Missing_NothingToConfirm()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("passed", null, "a.pdf", Report(VerificationOutcome.Passed) with
        {
            FixedBarcodes = FixedReport().FixedBarcodes
        });
        await store.SaveAsync("overridden", null, "b.pdf", FixedReport());
        Assert.True(await store.OverrideAsync("overridden", "customer approved by phone"));
        await store.SaveAsync("plain", null, "c.pdf", Report(VerificationOutcome.Blocked));

        const string reason = "fixed artwork on every label";
        Assert.Equal(ConfirmFixedStatus.NotBlocked, (await store.ConfirmFixedBarcodesAsync("passed", Scope, "Mike", reason)).Status);
        Assert.Equal(ConfirmFixedStatus.AlreadyOverridden, (await store.ConfirmFixedBarcodesAsync("overridden", Scope, "Mike", reason)).Status);
        Assert.Equal(ConfirmFixedStatus.NotFound, (await store.ConfirmFixedBarcodesAsync("missing", Scope, "Mike", reason)).Status);
        Assert.Equal(ConfirmFixedStatus.NothingToConfirm, (await store.ConfirmFixedBarcodesAsync("plain", Scope, "Mike", reason)).Status);

        Assert.Equal(0L, await ConfirmationRows());
        Assert.Equal("Blocked", (await store.GetByJobAsync("plain"))!.Outcome);
        Assert.Equal("Passed", (await store.GetByJobAsync("passed"))!.Outcome);
    }

    [Fact]
    public async Task Confirm_Concurrent_ExactlyOneReleases()
    {
        using (var scope = await InitScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            for (var i = 0; i < 10; i++) await store.SaveAsync($"j{i}", null, "out.pdf", FixedReport(false, "ORD5001", "ORD5002"));
        }

        for (var i = 0; i < 10; i++)
        {
            var job = $"j{i}";
            var jobScope = $"Klant{i}/40x25";
            using var a = _sp.CreateScope();
            using var b = _sp.CreateScope();
            var storeA = a.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            var storeB = b.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            var start = new TaskCompletionSource();
            var ta = Task.Run(async () => { await start.Task; return await storeA.ConfirmFixedBarcodesAsync(job, jobScope, "Mike", "fixed artwork from operator A"); });
            var tb = Task.Run(async () => { await start.Task; return await storeB.ConfirmFixedBarcodesAsync(job, jobScope, "Anna", "fixed artwork from operator B"); });
            start.SetResult();
            var results = await Task.WhenAll(ta, tb);

            Assert.Equal(1, results.Count(r => r.Status == ConfirmFixedStatus.Released));
            Assert.Equal(1, results.Count(r => r.Status == ConfirmFixedStatus.NotBlocked));
            var winner = results[0].Status == ConfirmFixedStatus.Released ? "Mike" : "Anna";

            using var check = _sp.CreateScope();
            var checkStore = check.ServiceProvider.GetRequiredService<IJobVerificationStore>();
            var approvals = await checkStore.GetApprovalsAsync(jobScope);
            Assert.Equal(2, approvals.Count);
            Assert.All(approvals, ap => Assert.Equal(winner, ap.ConfirmedBy));
            var stored = await checkStore.GetByJobAsync(job);
            Assert.Equal("Passed", stored!.Outcome);
            Assert.All(Stored(stored).FixedBarcodes, f => Assert.Equal(winner, f.ConfirmedBy));
        }
        Assert.Equal(20L, await ConfirmationRows());
    }

    [Fact]
    public async Task Confirm_ExistingApprovalInScope_KeepsOriginal()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "a.pdf", FixedReport());
        await store.SaveAsync("j2", null, "b.pdf", FixedReport());
        Assert.Equal(ConfirmFixedStatus.Released,
            (await store.ConfirmFixedBarcodesAsync("j1", Scope, "Anna", "fixed artwork on every label")).Status);
        var anna = Assert.Single(await store.GetApprovalsAsync(Scope));

        // j2 was verified before Anna's approval existed; confirming it under another spelling of the scope keeps Anna's.
        var result = await store.ConfirmFixedBarcodesAsync("j2", "WEBER/40X25", "Mike", "confirming the same barcode again");

        Assert.Equal(ConfirmFixedStatus.Released, result.Status);
        var approval = Assert.Single(await store.GetApprovalsAsync(Scope));
        Assert.Equal("Anna", approval.ConfirmedBy);
        Assert.Equal(anna.ConfirmedAt, approval.ConfirmedAt);
        var finding = Assert.Single(Stored((await store.GetByJobAsync("j2"))!).FixedBarcodes);
        Assert.Equal("Anna", finding.ConfirmedBy);
        Assert.Equal(Note("Anna", anna.ConfirmedAt), finding.Message);
        Assert.Equal(1L, await ConfirmationRows());
    }

    [Fact]
    public async Task Approvals_MatchScopeCaseInsensitively()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "a.pdf", FixedReport());
        await store.ConfirmFixedBarcodesAsync("j1", "Weber/40x25", "Mike", "fixed artwork on every label");

        Assert.Single(await store.GetApprovalsAsync("weber/40X25"));
        Assert.Single(await store.GetApprovalsAsync("Weber/40x25"));
        Assert.Empty(await store.GetApprovalsAsync("Weber/40x30"));
        Assert.Empty(await store.GetApprovalsAsync("job:j1"));
    }
    [Fact]
    public async Task Confirm_ScopeKeptAsGiven_TrailingSpaceIsAnotherScope()
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "a.pdf", FixedReport());

        Assert.Equal(ConfirmFixedStatus.Released,
            (await store.ConfirmFixedBarcodesAsync("j1", "Weber/40x25 ", "Mike", "fixed artwork on every label")).Status);

        Assert.Single(await store.GetApprovalsAsync("Weber/40x25 "));
        Assert.Empty(await store.GetApprovalsAsync("Weber/40x25"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Confirm_NullOrBlankScope_Invalid(string? blank)
    {
        using var scope = await InitScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        await store.SaveAsync("j1", null, "a.pdf", FixedReport());

        Assert.Equal(ConfirmFixedStatus.Invalid,
            (await store.ConfirmFixedBarcodesAsync("j1", blank!, "Mike", "fixed artwork on every label")).Status);
        Assert.Equal(0L, await ConfirmationRows());
        Assert.Empty(await store.GetApprovalsAsync(blank!));
    }
}
