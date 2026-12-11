namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>
    /// Pure layout maths for SheetBuilder's roll-label imposition: pages are stacked top-down on a
    /// 317mm wide sheet, centred horizontally, until the next page would exceed 980mm. Every sheet
    /// gets the same height (the "standard" height) so the press sees a constant repeat.
    /// No PDF library is involved, so every engine imposes from the identical plan.
    /// </summary>
    public static class ImpositionPlanner
    {
        // Kept as runtime float expressions so the arithmetic matches the original service exactly.
        public static readonly float SheetWidth = 317 / 25.4f * 72;
        public static readonly float MaxSheetHeight = 980 / 25.4f * 72;

        // Floating-point tolerance for precision errors (~0.0035mm)
        private const double Epsilon = 0.01;

        public static ImpositionPlan Create(IReadOnlyList<PageBox> sourcePages, int rotationAngle, bool reverseOrder)
        {
            int total = sourcePages.Count;
            ValidatePageSizes(sourcePages);

            // Imposition order: source page numbers (1-based) in the order they are placed.
            var pageNumbers = new int[total];
            var boxes = new PageBox[total];
            for (int i = 0; i < total; i++)
            {
                int sourceIndex = reverseOrder ? total - 1 - i : i;
                pageNumbers[i] = sourceIndex + 1;
                boxes[i] = sourcePages[sourceIndex];
            }

            float standardSheetHeight = CalculateStandardSheetHeight(boxes, MaxSheetHeight);
            var sheets = new List<Sheet>();
            int pageIndex = 0;

            while (pageIndex < total)
            {
                int pagesOnSheet = CountPagesThatFit(boxes, pageIndex, MaxSheetHeight, out _);
                var placements = new List<Placement>(pagesOnSheet);
                float currentY = standardSheetHeight;

                for (int j = 0; j < pagesOnSheet && pageIndex < total; j++, pageIndex++)
                {
                    var box = boxes[pageIndex];
                    float xOffset = (SheetWidth - box.Width) / 2;
                    currentY -= box.Height;
                    placements.Add(new Placement(pageNumbers[pageIndex], xOffset, currentY, box.Width, box.Height));
                }

                sheets.Add(new Sheet(SheetWidth, standardSheetHeight, placements));
            }

            return new ImpositionPlan(sheets, rotationAngle);
        }

        /// <summary>
        /// A page that cannot fit on any sheet would otherwise produce empty sheets forever
        /// (the loop never advances). Reject such input with a message the operator can act on.
        /// </summary>
        private static void ValidatePageSizes(IReadOnlyList<PageBox> pages)
        {
            for (int i = 0; i < pages.Count; i++)
            {
                var (width, height) = (pages[i].Width, pages[i].Height);
                if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0)
                {
                    throw new InvalidOperationException($"Page {i + 1} has an invalid size ({width} x {height} pt).");
                }
                if (height > MaxSheetHeight + Epsilon)
                {
                    throw new InvalidOperationException(
                        $"Page {i + 1} is {height * 25.4 / 72:F1}mm high; the maximum sheet height is {MaxSheetHeight * 25.4 / 72:F0}mm.");
                }
            }
        }

        private static int CountPagesThatFit(PageBox[] boxes, int start, float maxHeight, out float totalHeight)
        {
            totalHeight = 0;
            int count = 0;
            for (int j = start; j < boxes.Length; j++)
            {
                float height = boxes[j].Height;
                if (totalHeight + height > maxHeight + Epsilon)
                {
                    break;
                }
                totalHeight += height;
                count++;
            }
            return count;
        }

        /// <summary>
        /// Height of the first full sheet (simulating up to 10 sheets), so all sheets, including the
        /// last one, share one height. Falls back to the first sheet at least half the max height.
        /// </summary>
        private static float CalculateStandardSheetHeight(PageBox[] boxes, float maxHeight)
        {
            if (boxes.Length == 0)
                return maxHeight;

            var sheetHeights = new List<float>();
            int index = 0;
            int maxSheetsToSimulate = Math.Min(10, (int)Math.Ceiling(boxes.Length / 10.0));

            while (index < boxes.Length && sheetHeights.Count < maxSheetsToSimulate)
            {
                int count = CountPagesThatFit(boxes, index, maxHeight, out float height);
                if (count == 0)
                    break;
                sheetHeights.Add(height);
                index += count;
            }

            if (sheetHeights.Count == 0)
                return maxHeight;

            float standardHeight = sheetHeights[0];
            if (standardHeight < maxHeight * 0.5f && sheetHeights.Count > 1)
            {
                standardHeight = sheetHeights.Where(h => h >= maxHeight * 0.5f).FirstOrDefault(sheetHeights[0]);
            }
            return standardHeight;
        }
    }
}
