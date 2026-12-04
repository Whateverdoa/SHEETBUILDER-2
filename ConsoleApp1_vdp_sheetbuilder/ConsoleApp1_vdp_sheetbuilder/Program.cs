using ConsoleApp1_vdp_sheetbuilder.Services;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.IIS;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Configure IIS integration for large file uploads
builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = null; // Disable IIS upload limit; rely on downstream throttling
});

// Add services to the container.
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Register PDF processing service
// The PDF library behind the service is chosen by "Imposition:Engine" (default: itext)
builder.Services.AddSingleton<IImpositionEngine>(sp => ImpositionEngines.Create(
    builder.Configuration["Imposition:Engine"], sp.GetRequiredService<ILoggerFactory>().CreateLogger("Imposition"),
    stripEskoMetadata: builder.Configuration.GetValue("Imposition:StripEskoMetadata", false)));
builder.Services.AddScoped<IPdfProcessingService, PdfProcessingService>();

// Register progress service as singleton for job tracking across requests
builder.Services.AddSingleton<IProgressService, ProgressService>();

// Register upload reliability/idempotency helpers
builder.Services.Configure<UploadReliabilityOptions>(builder.Configuration.GetSection("UploadReliability"));
builder.Services.AddSingleton<IUploadReliabilityService, UploadReliabilityService>();

// Register background file cleanup service
builder.Services.AddHostedService<FileCleanupService>();

// Configure SQLite database for job history and reporting
var dbPath = Path.Combine(
    builder.Environment.ContentRootPath,
    builder.Configuration.GetValue<string>("Database:Path") ?? "Data/sheetbuilder.db"
);
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

builder.Services.AddDbContext<SheetBuilderDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// Register job history service
builder.Services.AddSingleton<IJobHistoryService, JobHistoryService>();

// Verification of generated sheets against the CSV
builder.Services.Configure<ConsoleApp1_vdp_sheetbuilder.Services.Verification.VerificationOptions>(
    builder.Configuration.GetSection("Verification"));
// Legacy Quick/Full in config (DefaultMode) are read as Rolls
builder.Services.PostConfigure<ConsoleApp1_vdp_sheetbuilder.Services.Verification.VerificationOptions>(o =>
    o.DefaultMode = ConsoleApp1_vdp_sheetbuilder.Services.Verification.VerificationModes.Normalize(o.DefaultMode));
builder.Services.AddScoped<ConsoleApp1_vdp_sheetbuilder.Services.Verification.IJobVerificationStore,
    ConsoleApp1_vdp_sheetbuilder.Services.Verification.JobVerificationStore>();
builder.Services.AddSingleton<ConsoleApp1_vdp_sheetbuilder.Services.Verification.IPageInspectorFactory,
    ConsoleApp1_vdp_sheetbuilder.Services.Verification.PdfPageInspectorFactory>();
// Cerm share access: one filesystem seam, one cached job-folder index (a full scan takes ~10 s), refreshed in the background
builder.Services.AddSingleton(ConsoleApp1_vdp_sheetbuilder.Services.Verification.CermFs.Real);
builder.Services.AddSingleton(sp => new ConsoleApp1_vdp_sheetbuilder.Services.Verification.CermJobIndex(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ConsoleApp1_vdp_sheetbuilder.Services.Verification.VerificationOptions>>().Value,
    sp.GetRequiredService<ConsoleApp1_vdp_sheetbuilder.Services.Verification.CermFs>()));
builder.Services.AddHostedService<ConsoleApp1_vdp_sheetbuilder.Services.Verification.CermIndexRefreshService>();

// Shadow verification (decision D-B, default policy): advisory background checks of every new job
builder.Services.Configure<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowOptions>(builder.Configuration.GetSection("Shadow"));
builder.Services.AddSingleton(sp => new ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowSpool(
    Path.Combine(sp.GetRequiredService<JobFileStorage>().Root, "shadow"),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowOptions>>().Value));
builder.Services.AddSingleton<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowProcessor>();
builder.Services.AddHostedService<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowWorker>();

// Configure reporting options
builder.Services.Configure<ReportingOptions>(builder.Configuration.GetSection("Reporting"));

// Register report service
builder.Services.AddScoped<IReportService, ReportService>();

// Register daily report background service
builder.Services.AddHostedService<DailyReportBackgroundService>();

// Register HttpContextAccessor for timeout middleware
builder.Services.AddHttpContextAccessor();

// Configure file upload handling for large PDFs and streaming scenarios
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = long.MaxValue;
    options.ValueLengthLimit = int.MaxValue;
    options.ValueCountLimit = int.MaxValue;
    options.KeyLengthLimit = int.MaxValue;
    options.MultipartHeadersLengthLimit = int.MaxValue;
    options.MultipartBoundaryLengthLimit = int.MaxValue;
    options.BufferBody = false; // Use streaming for large files instead of buffering
    options.MemoryBufferThreshold = 64 * 1024 * 1024; // 64MB threshold before streaming to disk
    options.BufferBodyLengthLimit = long.MaxValue;
});

// Configure Kestrel to handle large file uploads and network access
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Limits.MaxRequestBodySize = null; // Allow the controller to stream arbitrarily large payloads
    serverOptions.Limits.MinRequestBodyDataRate = null; // Allow slow uploads for large files
    serverOptions.Limits.MinResponseDataRate = null; // Allow slow responses
    serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(15); // Extended timeout for large files
    serverOptions.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(5); // Extended header timeout
    serverOptions.Limits.MaxResponseBufferSize = null; // Allow large responses
});

// Add CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

// Add configuration for file storage
builder.Services.Configure<FileStorageOptions>(options =>
{
    // Job files live outside wwwroot (default <ContentRoot>/Data/files) so they are only served through the
    // download API and its verification lock; can be overridden via appsettings.json or environment variables
    options.StorageDirectory = builder.Configuration.GetValue<string>("FileStorage:Directory") ?? FileStorageOptions.DefaultDirectory;
    options.AutoDeleteAfterDownload = builder.Configuration.GetValue<bool>("FileStorage:AutoDeleteAfterDownload", false);
    options.MaxStorageAgeDays = builder.Configuration.GetValue<int>("FileStorage:MaxStorageAgeDays", 7);
});

builder.Services.AddSingleton(sp => JobFileStorage.Create(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FileStorageOptions>>().Value,
    sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
    sp.GetRequiredService<IWebHostEnvironment>().WebRootPath));

var app = builder.Build();

// Fail at startup, not on the first upload, when the storage folder would be public
app.Services.GetRequiredService<JobFileStorage>().EnsureCreated();

// Configure request timeout for large file processing
app.Use(async (context, next) =>
{
    // Set longer timeout for PDF processing endpoints
    if (context.Request.Path.StartsWithSegments("/api/pdf/process"))
    {
        // Extend timeout to 15 minutes for large file processing
        context.RequestAborted.Register(() => { /* Handle timeout gracefully */ });
    }
    await next();
});

// Configure the HTTP request pipeline.
// Enable Swagger for all environments (useful for API testing)
app.UseSwagger();
app.UseSwaggerUI();

if (app.Environment.IsDevelopment())
{
    // Additional development-specific configurations can go here
}

app.UseHttpsRedirection();
app.UseCors("AllowAll");

// Job files used to live in wwwroot/uploads; leftovers there must not be served around the download lock
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

app.UseStaticFiles();

app.UseAuthorization();

app.MapControllers();

// Initialize database
await DatabaseInitializer.InitializeAsync(app.Services);

app.Run();

public partial class Program
{
}
