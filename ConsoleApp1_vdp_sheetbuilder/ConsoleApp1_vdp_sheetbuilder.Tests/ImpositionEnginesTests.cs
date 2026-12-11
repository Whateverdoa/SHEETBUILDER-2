using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public sealed class ImpositionEnginesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" iText ")]
    public void KnownOrMissingName_ResolvesToIText(string? name)
    {
        Assert.Equal("itext", ImpositionEngines.Create(name, NullLogger.Instance).Name);
    }

    [Fact]
    public void UnknownName_FallsBackToIText_AndWarns()
    {
        var logger = new RecordingLogger();

        var engine = ImpositionEngines.Create("pdfsharpp", logger);

        Assert.Equal("itext", engine.Name);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("pdfsharpp"));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
