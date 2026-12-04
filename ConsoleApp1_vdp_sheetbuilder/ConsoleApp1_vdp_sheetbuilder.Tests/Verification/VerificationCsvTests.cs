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

    // --- Stage 1: layouts recognised by column name (2026-12-04 real jobs) ---

    [Fact]
    public void Read_ReorderedHeaderWithExtraColumns_IsSupported()
    {
        var r = VerificationCsv.Read(Write("﻿Kolom_1;hoofdtekst_1;omschrijving_1;pdf_1;kleur_1;datum_1;Kolom_2;hoofdtekst_2;omschrijving_2;pdf_2;kleur_2;datum_2\n" +
                                           "H004 - 01.01.27;H004;;stans.pdf;roze.pdf;01.01.27;H005 - 02.01.27;H005;Rol 1 | x;leeg.pdf;groen.pdf;02.01.27\n"));
        Assert.Equal(CsvLayout.Supported, r.Layout);
        var csv = r.Csv!;
        Assert.Equal(2, csv.LaneCount);
        Assert.Equal("H005 - 02.01.27", csv.Value(1, 2));
        Assert.Equal("leeg.pdf", csv.Background(1, 2));
        Assert.Equal("Rol 1 | x", csv.Description(1, 2));
        Assert.True(csv.IsCovered(1, 1, new[] { "stans.pdf" }));
        Assert.Equal("Kolom_2", csv.ValueColumn(2));
    }

    [Fact]
    public void Read_LowestNumberedKolomIsTheValue_AndPdfMatchesCaseInsensitively()
    {
        var csv = VerificationCsv.Read(Write("kolom2_1,kolom1_1,beeld_1,omschrijving_1,Pdf_1,versie_1\n0099,0016,groen_JAN.pdf,,leeg.pdf,SF01\n")).Csv!;
        Assert.Equal("0016", csv.Value(1, 1));
        Assert.Equal("kolom1_1", csv.ValueColumn(1));
        Assert.Equal("leeg.pdf", csv.Background(1, 1));
    }

    [Fact]
    public void BarcodeValue_IsUrlWhenPresent_ElseValue()
    {
        var withUrl = VerificationCsv.Read(Write("Kolom_1,url_1,pdf_1,omschrijving_1\nBNKSS2,https://x.nl/q/BNKSS2,leeg.pdf,\n")).Csv!;
        Assert.Equal("BNKSS2", withUrl.Value(1, 1));
        Assert.Equal("https://x.nl/q/BNKSS2", withUrl.BarcodeValue(1, 1));
        Assert.Equal("url_1", withUrl.BarcodeColumn(1));
        var plain = VerificationCsv.Read(Write(Header + "A1,leeg.pdf,\n")).Csv!;
        Assert.Equal("A1", plain.BarcodeValue(1, 1));
        Assert.Equal("Kolom_1", plain.BarcodeColumn(1));
    }

    [Fact]
    public void Cells_ListsEveryNonEmptyNamedCellOfARow()
    {
        var csv = VerificationCsv.Read(Write("Kolom_1;hoofdtekst_1;pdf_1;datum_1\nP065 - 18.03.27;P065;leeg.pdf;\n")).Csv!;
        Assert.Equal(new[] { new CsvCell(1, "Kolom_1", "P065 - 18.03.27"), new CsvCell(1, "hoofdtekst_1", "P065"), new CsvCell(1, "pdf_1", "leeg.pdf") },
            csv.Cells(1));
    }

    [Theory]
    [InlineData("pdf_1,omschrijving_1,Artnr_1,sluitbarcode_1\nleeg.pdf,Thee | Rol 36 | 1000 etiketten,,00000000\n")]
    [InlineData("pdf_1,omschrijving_1,Artnr_1,sluitbarcode_1,etiketnummer_1\nart0.pdf,,A1,01409178,100001\n")]
    public void Read_DfNaarCsv_IsNotSupported_WithItsOwnReason(string content)
    {
        var r = VerificationCsv.Read(Write(content));
        Assert.Equal(CsvLayout.DfNaarCsv, r.Layout);
        Assert.Null(r.Csv);
        Assert.Equal(NotCheckedReasons.DfNaarCsv, r.ReasonCode);
        Assert.StartsWith("Not checked: df_naar_csv CSV", r.Headline);
    }

    [Theory]
    [InlineData("Code,File\n1,a.pdf\n", "Kolom_1")]
    [InlineData("Kolom_1,pdf_1,Kolom_3,pdf_3\nA,leeg.pdf,B,leeg.pdf\n", "1..n")]
    [InlineData("Kolom_1,pdf_1,PDF_1\nA,leeg.pdf,leeg.pdf\n", "two pdf columns")]
    [InlineData("Kolom_1,omschrijving_1\nA,\n", "no pdf column")]
    public void Read_UnknownLayout_IsNotSupported_AndExplainsWhy(string content, string explanation)
    {
        var r = VerificationCsv.Read(Write(content));
        Assert.Equal(CsvLayout.Unrecognised, r.Layout);
        Assert.Null(r.Csv);
        Assert.Equal(NotCheckedReasons.UnknownLayout, r.ReasonCode);
        Assert.StartsWith("Not checked: CSV layout not recognised", r.Headline);
        Assert.Contains(explanation, r.Headline);
    }

    [Fact]
    public void Read_EmptyFile_StillThrows_SoTheJobFailsClosed()
    {
        Assert.Throws<InvalidDataException>(() => VerificationCsv.Read(Write("")));
    }
}

