using BotMercati.Engine.Bot;

namespace BotMercati.Tests.Engine;

public class CsvImportTests
{
    [Fact] public void ImportCsv_ItalianFormats()
    {
        var r = CsvImport.Parse("\uFEFFSimbolo;Quantità;Prezzo medio;Data;Commissioni\r\nENI.MI;1.200;13,456;15/03/2025;€ 2,95\r\n\r\nvwce.mi;0,5;€ 1.234,56;2025-04-01;\r\n");
        Assert.Empty(r.Errors); Assert.Equal(2, r.Rows.Count);
        Assert.Equal(("ENI.MI", 1200m, 13.456m, (DateOnly?)new DateOnly(2025, 3, 15), 2.95m), (r.Rows[0].Symbol, r.Rows[0].Quantity, r.Rows[0].AverageCostEur, r.Rows[0].Date, r.Rows[0].FeesEur));
        Assert.Equal(("VWCE.MI", 0.5m, 1234.56m, (DateOnly?)new DateOnly(2025, 4, 1), 0m), (r.Rows[1].Symbol, r.Rows[1].Quantity, r.Rows[1].AverageCostEur, r.Rows[1].Date, r.Rows[1].FeesEur));
        var en = CsvImport.Parse("Symbol,Quantity,Average cost,Date,Fees\nAAPL,10,182.5,2025-01-02,1\nMSFT,3,\"1.234,50\",,0\n");
        Assert.Empty(en.Errors);
        Assert.Equal((10m, 182.5m, 1m), (en.Rows[0].Quantity, en.Rows[0].AverageCostEur, en.Rows[0].FeesEur));
        Assert.Equal((1234.5m, (DateOnly?)null), (en.Rows[1].AverageCostEur, en.Rows[1].Date));
    }
    [Fact] public void ImportCsv_BadRowReported()
    {
        var r = CsvImport.Parse("Simbolo;Quantità;Prezzo medio\nENI.MI;10;13,5\nISP.MI;dieci;3,1\n;5;2\nUCG.MI;5;40,1;99\nSTLAM.MI;7;15\n");
        Assert.Equal(new[] { "ENI.MI", "STLAM.MI" }, r.Rows.Select(x => x.Symbol));
        Assert.Equal(new[] { 3, 4, 5 }, r.Errors.Select(e => e.Row));
        Assert.StartsWith("Riga 3:", r.Errors[0].Message); Assert.Contains("quantità", r.Errors[0].Message);
        Assert.Contains("simbolo", r.Errors[1].Message); Assert.Contains("colonne", r.Errors[2].Message);
        var noHeader = Assert.Single(CsvImport.Parse("Nome;Quantità\nENI;1\n").Errors);
        Assert.Equal(1, noHeader.Row); Assert.Contains("Simbolo", noHeader.Message);
    }
    [Theory] [InlineData("\r\n")] [InlineData("\n")] [InlineData("\r")]
    public void ImportCsv_AnyLineEnding_AndPaddedFields(string eol)
    {
        var r = CsvImport.Parse($"Simbolo ; Quantità ; Prezzo medio{eol}  eni.mi ; 1.200 ;  13,5 {eol}{eol}isp.mi;3;2,1{eol}");
        Assert.Empty(r.Errors);
        Assert.Equal(new[] { ("ENI.MI", 1200m, 13.5m), ("ISP.MI", 3m, 2.1m) }, r.Rows.Select(x => (x.Symbol, x.Quantity, x.AverageCostEur)));
        Assert.Equal(new[] { 2, 4 }, r.Rows.Select(x => x.Row));
    }
    [Fact] public void ImportCsv_CommaFile_ThousandsDotsAreAmbiguous_DecimalPointAccepted()                   // final review F18
    {
        var r = CsvImport.Parse("Symbol,Quantity,Average cost\nENI.MI,1.200,13.5\nISP.MI,1.5,3\nUCG.MI,10,1.234\nAAPL,0.123,180\n");
        Assert.Equal(new[] { ("ISP.MI", 1.5m, 3m), ("AAPL", 0.123m, 180m) }, r.Rows.Select(x => (x.Symbol, x.Quantity, x.AverageCostEur)));
        Assert.Equal(new[] { "Riga 2: numero ambiguo \"1.200\": usa ; come separatore o scrivi 1200", "Riga 4: numero ambiguo \"1.234\": usa ; come separatore o scrivi 1234" },
            r.Errors.Select(e => e.Message));
        var semi = CsvImport.Parse("Simbolo;Quantità;Prezzo medio\nENI.MI;0.123;13,5\n");
        Assert.Contains("quantità non valida \"0.123\"", Assert.Single(semi.Errors).Message);                    // ; file: 0.123 is never 123
    }
    [Fact] public void ImportCsv_AllEmptyRow_IsBlankNotAnError()
    {
        var r = CsvImport.Parse("Simbolo;Quantità;Prezzo medio;Data\nENI.MI;1;2;\n;;;\n  ;  ;;\nISP.MI;3;4;\n");
        Assert.Empty(r.Errors); Assert.Equal(2, r.Rows.Count);
    }
}
