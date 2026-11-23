using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class VerificationCsvTests
{
    private static string Write(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Load_ReadsLanesAndRows()
    {
        var csv = VerificationCsv.Load(Write("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\nD2640001,leeg.pdf,,D2656001,stans.pdf,\n"));
        Assert.Equal(2, csv.LaneCount);
        Assert.Equal(1, csv.RowCount);
        Assert.Equal("D2656001", csv.Value(1, 2));
        Assert.Equal("leeg.pdf", csv.Background(1, 1));
        Assert.True(csv.IsCovered(1, 2, new[] { "stans.pdf" }));
        Assert.False(csv.IsCovered(1, 1, new[] { "stans.pdf" }));
    }

    [Fact]
    public void IsCovered_IsCaseInsensitive()
    {
        var csv = VerificationCsv.Load(Write("Kolom_1,pdf_1,omschrijving_1\n1,STANS.pdf,\n"));
        Assert.True(csv.IsCovered(1, 1, new[] { "stans.pdf" }));
    }

    [Fact]
    public void Load_AcceptsSemicolonBomCrlfAndQuotes()
    {
        var csv = VerificationCsv.Load(Write("﻿Kolom_1;pdf_1;omschrijving_1\r\n\"0012\";leeg.pdf;\"Rulle 01 | a; b\"\r\n"));
        Assert.Equal("0012", csv.Value(1, 1));
        Assert.Equal(1, csv.RowCount);
    }

    [Fact]
    public void Load_RejectsNonStandardHeader()
    {
        var ex = Assert.Throws<InvalidDataException>(() => VerificationCsv.Load(Write("Code,File\n1,a.pdf\n")));
        Assert.Contains("Kolom_1", ex.Message);
    }

    private const string Header = "Kolom_1,pdf_1,omschrijving_1\n";

    [Fact]
    public void Load_KeepsEmptyMiddleRow_SoRowEqualsPage()
    {
        var csv = VerificationCsv.Load(Write(Header + "A1,leeg.pdf,\n,,\nC3,leeg.pdf,\n"));
        Assert.Equal(3, csv.RowCount);
        Assert.Equal("A1", csv.Value(1, 1));
        Assert.Equal("", csv.Value(2, 1));
        Assert.Equal("C3", csv.Value(3, 1));
    }

    [Fact]
    public void Load_DropsTrailingEmptyAndWhitespaceLines()
    {
        var csv = VerificationCsv.Load(Write(Header + "A1,leeg.pdf,\r\nB2,leeg.pdf,\r\n\r\n,,\r\n   \r\n"));
        Assert.Equal(2, csv.RowCount);
        Assert.Equal("B2", csv.Value(2, 1));
    }
}
