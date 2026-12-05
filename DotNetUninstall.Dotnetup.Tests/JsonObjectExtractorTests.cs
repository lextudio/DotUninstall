using DotNetUninstall.Dotnetup;
using NUnit.Framework;

namespace DotNetUninstall.Dotnetup.Tests;

/// <summary>
/// The extractor must find the JSON payload when it is wrapped in other output, and must refuse to
/// return anything when there is no well-formed object — never a half-parsed document.
/// </summary>
[TestFixture]
public class JsonObjectExtractorTests
{
    [Test]
    public void ExtractsPlainObject()
    {
        Assert.That(JsonObjectExtractor.TryExtract("""{"a":1}""", out var json), Is.True);
        Assert.That(json, Is.EqualTo("""{"a":1}"""));
    }

    [Test]
    public void ExtractsObjectSurroundedByOutput()
    {
        var output = "Verifying...\n{\"a\":1}\nDone.\n";

        Assert.That(JsonObjectExtractor.TryExtract(output, out var json), Is.True);
        Assert.That(json, Is.EqualTo("""{"a":1}"""));
    }

    [Test]
    public void IgnoresBracesInsideStrings()
    {
        var output = """{ "note": "use {curly} braces", "n": 1 } trailing""";

        Assert.That(JsonObjectExtractor.TryExtract(output, out var json), Is.True);
        Assert.That(json, Is.EqualTo("""{ "note": "use {curly} braces", "n": 1 }"""));
    }

    [Test]
    public void IgnoresEscapedQuotesInsideStrings()
    {
        var output = """{ "note": "a \" brace } here", "n": 1 }""";

        Assert.That(JsonObjectExtractor.TryExtract(output, out var json), Is.True);
        Assert.That(json, Does.EndWith("\"n\": 1 }"));
    }

    [Test]
    public void ReturnsFalseWhenThereIsNoObject()
    {
        Assert.That(JsonObjectExtractor.TryExtract("no json here", out _), Is.False);
        Assert.That(JsonObjectExtractor.TryExtract(string.Empty, out _), Is.False);
        Assert.That(JsonObjectExtractor.TryExtract(null!, out _), Is.False);
    }

    [Test]
    public void ReturnsFalseForUnbalancedBraces()
    {
        Assert.That(JsonObjectExtractor.TryExtract("""{ "a": 1 """, out _), Is.False);
    }
}
