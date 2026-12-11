namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>Resolves the engine named by the "Imposition:Engine" setting at startup.</summary>
    public static class ImpositionEngines
    {
        public const string DefaultName = "itext";

        /// <summary>
        /// Unknown names fall back to iText with a warning: a typo in configuration must never stop
        /// the press, and iText is the proven engine.
        /// </summary>
        public static IImpositionEngine Create(string? configuredName, ILogger logger, bool stripEskoMetadata = false)
        {
            var name = string.IsNullOrWhiteSpace(configuredName) ? DefaultName : configuredName.Trim().ToLowerInvariant();

            switch (name)
            {
                case "itext":
                    return new ITextImpositionEngine(stripEskoMetadata);
                default:
                    logger.LogWarning("Unknown imposition engine '{Engine}' in Imposition:Engine; falling back to '{Default}'. Known engines: itext.",
                        configuredName, DefaultName);
                    return new ITextImpositionEngine(stripEskoMetadata);
            }
        }
    }
}
