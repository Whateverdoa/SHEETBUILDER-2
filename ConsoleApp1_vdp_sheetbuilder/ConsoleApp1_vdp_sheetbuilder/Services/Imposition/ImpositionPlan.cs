namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>Size of a source page in PDF points (its media box, unrotated).</summary>
    public readonly record struct PageBox(float Width, float Height);

    /// <summary>
    /// One source page placed on a sheet. <see cref="X"/>/<see cref="Y"/> is the lower-left corner
    /// of the unrotated page box in sheet coordinates; the plan's rotation turns the page about the
    /// centre of that box.
    /// </summary>
    public readonly record struct Placement(int SourcePageNumber, float X, float Y, float Width, float Height);

    public sealed record Sheet(float Width, float Height, IReadOnlyList<Placement> Placements);

    /// <summary>
    /// Library-independent description of an imposition job: which source page lands on which
    /// sheet, where, and at what rotation. Any <see cref="IImpositionEngine"/> can render it.
    /// </summary>
    public sealed record ImpositionPlan(IReadOnlyList<Sheet> Sheets, int RotationAngle)
    {
        public int PlacementCount => Sheets.Sum(s => s.Placements.Count);
    }
}
