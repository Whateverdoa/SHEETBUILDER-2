namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>Resolves the engine named by the "Imposition:Engine" setting at startup.</summary>
    public static class ImpositionEngines
    {
        public const string DefaultName = "itext";

        /// <summary>
        /// Unknown names, or an engine that cannot start (e.g. the qpdf helper is missing), fall back
        /// to iText with a warning: a configuration mistake must never stop the press, and iText is
        /// the proven engine.
        /// </summary>
        /// <param name="qpdfHelperPath">Path to native/qpdf-imposer's binary; defaults to next to the app.</param>
        public static IImpositionEngine Create(string? configuredName, ILogger logger, bool stripEskoMetadata = false,
            string? qpdfHelperPath = null)
        {
            var name = string.IsNullOrWhiteSpace(configuredName) ? DefaultName : configuredName.Trim().ToLowerInvariant();

            switch (name)
            {
                case "itext":
                    return new ITextImpositionEngine(stripEskoMetadata);
                case "qpdf":
                    var helper = string.IsNullOrWhiteSpace(qpdfHelperPath)
                        ? Path.Combine(AppContext.BaseDirectory, QpdfImpositionEngine.HelperFileName)
                        : qpdfHelperPath;
                    try
                    {
                        return new QpdfImpositionEngine(helper);
                    }
                    catch (FileNotFoundException)
                    {
                        logger.LogWarning("Imposition engine 'qpdf' selected but helper {Helper} was not found; falling back to '{Default}'.",
                            helper, DefaultName);
                        return new ITextImpositionEngine(stripEskoMetadata);
                    }
                default:
                    logger.LogWarning("Unknown imposition engine '{Engine}' in Imposition:Engine; falling back to '{Default}'. Known engines: itext, qpdf.",
                        configuredName, DefaultName);
                    return new ITextImpositionEngine(stripEskoMetadata);
            }
        }
    }
}
