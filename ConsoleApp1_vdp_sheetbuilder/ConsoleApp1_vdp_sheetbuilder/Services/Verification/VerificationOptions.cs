namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public enum VerificationMode { Off, Quick, Full }

/// <summary>Options for CSV barcode verification (config section "Verification").</summary>
public class VerificationOptions
{
    public VerificationMode DefaultMode { get; set; } = VerificationMode.Quick;
    public string CermRoot { get; set; } = "/Volumes/Cerm/VDP";
    public string[] CoveringBackgrounds { get; set; } = new[] { "stans.pdf" };
    public int QuickRows { get; set; } = 10;
    public int LookupTimeoutSeconds { get; set; } = 3;
    /// <summary>Max wait for a miss-triggered job-folder index refresh (a full Cerm scan takes ~10 s).</summary>
    public int IndexRefreshWaitSeconds { get; set; } = 20;
}
