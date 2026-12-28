using System.Text;
using System.Text.RegularExpressions;
using Setplecs.Core.Localization;
using Setplecs.Core.Model;
using Setplecs.Core.Portability;

namespace Setplecs.Core.Tests;

/// <summary>The Spanish translation is complete and its placeholders match the English text.</summary>
public sealed partial class LocalizationTests
{
    [GeneratedRegex(@"\bL\.T\(""((?:\\.|[^""\\])*)""\)")]
    private static partial Regex CodeText();

    [GeneratedRegex(@"\{loc:Tr '((?:\\.|[^'\\])*)'\}")]
    private static partial Regex XamlText();

    [GeneratedRegex(@"\{(\d+)[^}]*\}")]
    private static partial Regex Placeholder();

    private static string Source => Path.Combine(Lab.RepoRoot, "src");

    [Fact]
    public void EveryTextInCode_HasSpanish()
    {
        var missing = Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => CodeText().Matches(File.ReadAllText(f)).Select(m => Regex.Unescape(m.Groups[1].Value)))
            .Concat(Directory.EnumerateFiles(Source, "*.xaml", SearchOption.AllDirectories)
                .SelectMany(f => XamlText().Matches(File.ReadAllText(f)).Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Replace("\\'", "'"))))
            .Distinct().Where(t => !L.SpanishTexts.ContainsKey(t)).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void Placeholders_Match()
    {
        static string Holes(string s) => string.Join(",", Placeholder().Matches(s).Select(m => m.Groups[1].Value).Distinct().Order());
        Assert.Empty(L.SpanishTexts.Where(t => Holes(t.Key) != Holes(t.Value)).Select(t => t.Key));
    }

    [Fact]
    public void XamlDictionaries_HaveTheSameKeys()
    {
        static string[] Keys(string file) => [.. Regex.Matches(File.ReadAllText(Path.Combine(Source, "Setplecs.App", "Resources", file)), "x:Key=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal)];
        Assert.Equal(Keys("Strings.en.xaml"), Keys("Strings.es.xaml"));
    }

    /// <summary>Changing the language must not turn off the read-only protection of production.</summary>
    [Theory]
    [InlineData("Production", true)] [InlineData("Producción", true)] [InlineData("producción", true)]
    [InlineData("Lab", false)] [InlineData("Laboratorio", false)] [InlineData("", false)]
    public void Production_IsRecognizedInBothLanguages(string environment, bool readOnly)
        => Assert.Equal(readOnly, Environments.IsProduction(environment));

    [Fact]
    public void Csv_WithSpanishColumns_IsStillAccepted()
    {
        const string csv = "cliente;sede;nombre;host;protocolo;puerto;usuario;entorno;contraseña\n" +
                           "Cliente Norte;Bilbao;dc01;10.20.1.24;RDP;3389;admin;Producción;NoDebeImportarse\n";
        var r = Importers.ParseCsv(Encoding.UTF8.GetBytes(csv), "inv.csv");
        var c = Assert.Single(r.Candidates);
        Assert.Equal(("Cliente Norte", "Bilbao", "dc01", 3389), (c.SpaceName, c.SiteName, c.Name, c.Port));
        Assert.Contains(r.Warnings, w => w.Contains("contraseña"));
        Assert.DoesNotContain("NoDebeImportarse", string.Join("\n", r.Warnings));
    }
}
