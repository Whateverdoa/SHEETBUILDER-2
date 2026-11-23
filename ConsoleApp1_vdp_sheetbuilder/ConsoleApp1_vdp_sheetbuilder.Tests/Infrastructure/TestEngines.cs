using System;
using System.IO;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;

/// <summary>Engines under test. The qpdf helper is copied next to the tests when native/qpdf-imposer is built.</summary>
public static class TestEngines
{
    public static string QpdfHelperPath => Path.Combine(AppContext.BaseDirectory, QpdfImpositionEngine.HelperFileName);

    public static bool IsAvailable(string name) => name != "qpdf" || File.Exists(QpdfHelperPath);

    public static IImpositionEngine Create(string name) => name switch
    {
        "itext" => new ITextImpositionEngine(),
        "qpdf" => new QpdfImpositionEngine(QpdfHelperPath),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };
}
