using System;
using System.Linq;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public sealed class ImpositionPlannerTests
{
    private const float Mm = 72 / 25.4f;

    private static PageBox[] Labels(int count, float widthMm = 100, float heightMm = 150) =>
        Enumerable.Range(0, count).Select(_ => new PageBox(widthMm * Mm, heightMm * Mm)).ToArray();

    [Fact]
    public void StacksPagesTopDown_UntilMaxSheetHeight()
    {
        // 980mm / 150mm => 6 labels per sheet; 14 labels => 6 + 6 + 2
        var plan = ImpositionPlanner.Create(Labels(14), rotationAngle: 0, reverseOrder: false);

        Assert.Equal(new[] { 6, 6, 2 }, plan.Sheets.Select(s => s.Placements.Count));
        var first = plan.Sheets[0];
        Assert.Equal(ImpositionPlanner.SheetWidth, first.Width);
        Assert.Equal(6 * 150 * Mm, first.Height, 3);
        Assert.Equal(first.Height - 150 * Mm, first.Placements[0].Y, 3);
        Assert.Equal(0, first.Placements[5].Y, 3);
    }

    [Fact]
    public void EverySheet_UsesTheStandardHeight_IncludingTheShortLastSheet()
    {
        var plan = ImpositionPlanner.Create(Labels(14), rotationAngle: 0, reverseOrder: false);

        Assert.All(plan.Sheets, s => Assert.Equal(plan.Sheets[0].Height, s.Height));
    }

    [Fact]
    public void CentresPagesHorizontally()
    {
        var plan = ImpositionPlanner.Create(Labels(1, widthMm: 100), rotationAngle: 0, reverseOrder: false);

        Assert.Equal((ImpositionPlanner.SheetWidth - 100 * Mm) / 2, plan.Sheets[0].Placements[0].X, 3);
    }

    [Fact]
    public void Reverse_PlacesLastSourcePageFirst()
    {
        var plan = ImpositionPlanner.Create(Labels(14), rotationAngle: 180, reverseOrder: true);

        var order = plan.Sheets.SelectMany(s => s.Placements).Select(p => p.SourcePageNumber);
        Assert.Equal(Enumerable.Range(1, 14).Reverse(), order);
        Assert.Equal(180, plan.RotationAngle);
    }

    [Fact]
    public void Reverse_GroupsByReversedSizes()
    {
        // Mixed sizes: grouping must follow the order pages are actually placed in.
        var pages = Labels(6, heightMm: 150).Concat(Labels(1, heightMm: 900)).ToArray();

        var forward = ImpositionPlanner.Create(pages, 0, reverseOrder: false);
        var reversed = ImpositionPlanner.Create(pages, 0, reverseOrder: true);

        Assert.Equal(new[] { 6, 1 }, forward.Sheets.Select(s => s.Placements.Count));
        Assert.Equal(new[] { 1, 6 }, reversed.Sheets.Select(s => s.Placements.Count));
    }

    [Fact]
    public void PageTallerThanSheet_IsRejected_InsteadOfLoopingForever()
    {
        var pages = Labels(2).Append(new PageBox(100 * Mm, 1200 * Mm)).ToArray();

        var ex = Assert.Throws<InvalidOperationException>(() => ImpositionPlanner.Create(pages, 0, false));
        Assert.Contains("Page 3", ex.Message);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-10f)]
    [InlineData(float.NaN)]
    public void NonPositivePageHeight_IsRejected(float height)
    {
        var pages = new[] { new PageBox(100 * Mm, height) };

        Assert.Throws<InvalidOperationException>(() => ImpositionPlanner.Create(pages, 0, false));
    }

    [Fact]
    public void EmptyDocument_HasNoSheets()
    {
        Assert.Empty(ImpositionPlanner.Create(new PageBox[0], 0, false).Sheets);
    }
}
