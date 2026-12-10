namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum VerificationMode
{
    Off,
    Rolls,
    /// <summary>Legacy value kept so old JSON, database rows, config and form posts still parse; read as Rolls.</summary>
    Quick,
    /// <summary>Legacy value kept so old JSON, database rows, config and form posts still parse; read as Rolls.</summary>
    Full
}

public static class VerificationModes
{
    /// <summary>Maps the legacy Quick/Full values to Rolls; Off and Rolls are unchanged.</summary>
    public static VerificationMode Normalize(VerificationMode mode) =>
        mode is VerificationMode.Quick or VerificationMode.Full ? VerificationMode.Rolls : mode;
}

/// <summary>Options for CSV barcode verification (config section "Verification").</summary>
public class VerificationOptions
{
    public VerificationMode DefaultMode { get; set; } = VerificationMode.Rolls;
    /// <summary>
    /// Shadow (default): every new job is verified in the background and the result is advisory ("would block");
    /// the job and its download never wait for it. Enforce: the check runs inline and a Blocked job is locked.
    /// </summary>
    public VerificationPolicy Policy { get; set; } = VerificationPolicy.Shadow;
    public string CermRoot { get; set; } = "/Volumes/Cerm/VDP";
    public string[] CoveringBackgrounds { get; set; } = new[] { "stans.pdf" };
    /// <summary>Rows checked at each end of every production roll (and of the whole job).</summary>
    public int RollBoundaryRows { get; set; } = 5;
    /// <summary>First/last rows checked when the CSV has no roll structure.</summary>
    public int FallbackRows { get; set; } = 10;
    /// <summary>CSV names containing one of these as a whole token (e.g. "..._proef.csv") are ignored when picking a CSV, unless nothing else is left.</summary>
    public string[] CsvIgnoreWords { get; set; } = new[] { "proef", "proof", "test" };
    /// <summary>R4: pick/confirm a CSV by sampling PDF pages against the candidates.</summary>
    public bool ContentPickEnabled { get; set; } = true;
    /// <summary>R4: share of sampled values that must sit in the candidate's matching lane.</summary>
    public double ContentMatchThreshold { get; set; } = 0.8;
    /// <summary>R4: at most this many candidates are checked, in the order given.</summary>
    public int ContentCheckMaxCandidates { get; set; } = 5;
    public int LookupTimeoutSeconds { get; set; } = 3;
    /// <summary>Max wait for a miss-triggered job-folder index refresh (a full Cerm scan takes ~10 s).</summary>
    public int IndexRefreshWaitSeconds { get; set; } = 20;
    /// <summary>Verification workers per job. Each worker holds the whole PDF in memory (inputs reach 450 MB).</summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;
}

/// <summary>How a verification result is used (config Verification:Policy).</summary>
public enum VerificationPolicy { Enforce, Shadow }
