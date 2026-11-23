using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>
    /// Imposition engine backed by qpdf (Apache-2.0) through the native helper in
    /// native/qpdf-imposer. The C# planner decides the layout; the helper only renders it, so the
    /// result is placed exactly like the iText engine's (but with unrounded coordinates).
    /// </summary>
    public sealed class QpdfImpositionEngine : IImpositionEngine
    {
        public const string HelperFileName = "sheetbuilder-qpdf";

        private readonly string _helperPath;

        public QpdfImpositionEngine(string helperPath)
        {
            if (!File.Exists(helperPath))
            {
                throw new FileNotFoundException("qpdf imposition helper not found; build native/qpdf-imposer.", helperPath);
            }
            _helperPath = helperPath;
        }

        public string Name => "qpdf";

        public IImpositionSource OpenSource(string sourcePath) => new Source(_helperPath, sourcePath);

        private sealed class Source : IImpositionSource
        {
            private readonly string _helperPath;
            private readonly string _sourcePath;

            public Source(string helperPath, string sourcePath)
            {
                _helperPath = helperPath;
                _sourcePath = sourcePath;
                var boxes = new List<PageBox>();
                Run(new[] { "sizes", sourcePath }, line =>
                {
                    var parts = line.Split(' ');
                    boxes.Add(new PageBox(
                        float.Parse(parts[0], CultureInfo.InvariantCulture),
                        float.Parse(parts[1], CultureInfo.InvariantCulture)));
                });
                PageBoxes = boxes;
            }

            public IReadOnlyList<PageBox> PageBoxes { get; }

            public void Impose(ImpositionPlan plan, string outputPath, Action<int, int>? onSheetCompleted = null)
            {
                var planPath = outputPath + ".plan.txt";
                try
                {
                    File.WriteAllText(planPath, Serialize(plan));
                    Run(new[] { "impose", _sourcePath, planPath, outputPath }, line =>
                    {
                        // "S <sheetsDone> <pagesPlaced>"
                        if (onSheetCompleted != null && line.StartsWith("S ", StringComparison.Ordinal))
                        {
                            var parts = line.Split(' ');
                            onSheetCompleted(int.Parse(parts[1], CultureInfo.InvariantCulture),
                                int.Parse(parts[2], CultureInfo.InvariantCulture));
                        }
                    });
                }
                finally
                {
                    try { File.Delete(planPath); } catch (IOException) { }
                }
            }

            public void Dispose() { }

            private static string Serialize(ImpositionPlan plan)
            {
                // "R" round-trips the planner's floats exactly; invariant culture avoids decimal commas.
                static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);
                var sb = new StringBuilder();
                sb.Append("rotation ").Append(plan.RotationAngle.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var sheet in plan.Sheets)
                {
                    sb.Append("sheet ").Append(F(sheet.Width)).Append(' ').Append(F(sheet.Height)).Append('\n');
                    foreach (var p in sheet.Placements)
                    {
                        sb.Append("p ").Append(p.SourcePageNumber.ToString(CultureInfo.InvariantCulture))
                          .Append(' ').Append(F(p.X)).Append(' ').Append(F(p.Y))
                          .Append(' ').Append(F(p.Width)).Append(' ').Append(F(p.Height)).Append('\n');
                    }
                }
                return sb.ToString();
            }

            private void Run(string[] arguments, Action<string> onStdoutLine)
            {
                var start = new ProcessStartInfo(_helperPath)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                foreach (var argument in arguments)
                {
                    start.ArgumentList.Add(argument);
                }

                using var process = Process.Start(start)
                    ?? throw new InvalidOperationException($"Could not start {_helperPath}");
                var stderr = process.StandardError.ReadToEndAsync(); // drained concurrently: no pipe deadlock
                string? line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    onStdoutLine(line);
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"qpdf imposition failed (exit {process.ExitCode}): {stderr.Result.Trim()}");
                }
            }
        }
    }
}
