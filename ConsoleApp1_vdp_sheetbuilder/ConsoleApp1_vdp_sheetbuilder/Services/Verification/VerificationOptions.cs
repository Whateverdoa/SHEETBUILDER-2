namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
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
    /// <summary>Verification workers per job. Each worker holds the whole PDF in memory (inputs reach 450 MB).</summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;
}
