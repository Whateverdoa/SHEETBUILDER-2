namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>
    /// A PDF library that can read source page sizes and render an <see cref="ImpositionPlan"/>.
    /// The engine receives the whole plan at once so it can work in whatever order is fastest for it.
    /// </summary>
    public interface IImpositionEngine
    {
        string Name { get; }

        /// <summary>Opens the source once; the same handle is used for sizing and rendering.</summary>
        IImpositionSource OpenSource(string sourcePath);
    }

    public interface IImpositionSource : IDisposable
    {
        IReadOnlyList<PageBox> PageBoxes { get; }

        /// <param name="onSheetCompleted">Called after each sheet with (sheets completed, pages placed so far).</param>
        void Impose(ImpositionPlan plan, string outputPath, Action<int, int>? onSheetCompleted = null);
    }
}
