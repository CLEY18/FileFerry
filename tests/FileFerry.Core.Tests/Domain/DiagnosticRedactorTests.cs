using FileFerry.Core.Domain;

namespace FileFerry.Core.Tests.Domain;

/// <summary>
/// The mask a diagnostic wears to the store: every shape of credential that can ride inside a
/// .NET or Java exception text must come back starred; ordinary text must come back whole.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DiagnosticRedactorTests
{
    [Theory]
    [InlineData("Authorization: Bearer abcDEF012._~+=/xyz", "Authorization: Bearer ***")]
    [InlineData("header: bearer short", "header: bearer ***")]
    [InlineData("GET https://192.0.2.10/remote.php/dav/files/anna/a.txt failed", "GET https://192.0.2.10/remote.php/dav/files/anna/a.txt failed")]
    [InlineData("url https://192.0.2.10/dl?token=s3cr3tVal&file=1 timed out", "url https://192.0.2.10/dl?token=***&file=1 timed out")]
    [InlineData("access_token=abc123def", "access_token=***")]
    [InlineData("follow https://192.0.2.10/index.php/direct/Tok3n-9_ab/Docs/a.txt", "follow https://192.0.2.10/index.php/direct/***/Docs/a.txt")]
    [InlineData("The SSL connection could not be established", "The SSL connection could not be established")]
    public void Secrets_star_but_sentences_survive(string input, string expected) =>
        Assert.Equal(expected, DiagnosticRedactor.Redact(input));

    [Fact]
    public void Empty_text_passes_untouched() => Assert.Equal(string.Empty, DiagnosticRedactor.Redact(string.Empty));
}
