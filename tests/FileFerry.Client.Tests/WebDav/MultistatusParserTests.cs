using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;
using FileFerry.Core.Ports;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// Fixture units for <see cref="MultistatusParser"/> on recorded Nextcloud 207 responses:
/// Unicode hrefs, the collection's self entry, query trimming, 200-propstat selection, rotten entries.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MultistatusParserTests
{
    private const string Prefix = "/remote.php/dav/files/anna/";

    /// <summary>
    /// RFC 4918 allows fully-qualified hrefs and rewriting proxies do send them: the listing
    /// must own them as its own paths, not die on a prefix miss.
    /// </summary>
    [Fact]
    public void AbsoluteHrefs_LoseSchemeAndAuthority_BeforeThePrefixCheck()
    {
        const string Xml = """
            <?xml version="1.0"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>https://example.com/remote.php/dav/files/anna/sync/plain.txt</d:href>
                <d:propstat>
                  <d:prop>
                    <d:getetag>"e1"</d:getetag>
                    <d:getcontentlength>12</d:getcontentlength>
                  </d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>http://example.com/remote.php/dav/files/anna/sync/sub/</d:href>
                <d:propstat>
                  <d:prop>
                    <d:resourcetype><d:collection/></d:resourcetype>
                    <d:getetag>"d1"</d:getetag>
                  </d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var parsed = MultistatusParser.Parse(Xml, Prefix);

        Assert.True(parsed.IsSuccess, parsed.IsFailure ? parsed.Error.Message : string.Empty);
        var byPath = parsed.Value.ToDictionary(static e => e.Path.ToString());
        Assert.Equal("\"e1\"", byPath["sync/plain.txt"].ETag);
        Assert.Equal(EntryKind.Directory, byPath["sync/sub"].Kind);
    }

    /// <summary>
    /// Realistic Depth-1 response on the folder-pair root: self entry, a directory whose name is
    /// written in another script ("Rozdil"), a PDF with a query, a file with a 404-propstat.
    /// </summary>
    private const string RootListing = """
        <?xml version="1.0"?>
        <d:multistatus xmlns:d="DAV:" xmlns:s="http://sabredav.org/ns" xmlns:oc="http://owncloud.org/ns">
          <d:response>
            <d:href>/remote.php/dav/files/anna/sync/</d:href>
            <d:propstat>
              <d:prop>
                <d:resourcetype><d:collection/></d:resourcetype>
                <d:getetag>"abc123"</d:getetag>
                <d:getlastmodified>Wed, 05 Nov 2025 10:15:30 GMT</d:getlastmodified>
              </d:prop>
              <d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat>
          </d:response>
          <d:response>
            <d:href>/remote.php/dav/files/anna/sync/%D0%A0%D0%BE%D0%B7%D0%B4%D1%96%D0%BB/</d:href>
            <d:propstat>
              <d:prop>
                <d:resourcetype><d:collection/></d:resourcetype>
                <d:getetag>"def456"</d:getetag>
              </d:prop>
              <d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat>
          </d:response>
          <d:response>
            <d:href>/remote.php/dav/files/anna/sync/report%202026.pdf?fileid=4213</d:href>
            <d:propstat>
              <d:prop>
                <d:resourcetype/>
                <d:getetag>"7f3a-65f"</d:getetag>
                <d:getcontentlength>20485</d:getcontentlength>
                <d:getlastmodified>Tue, 04 Nov 2025 08:00:00 GMT</d:getlastmodified>
              </d:prop>
              <d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat>
          </d:response>
          <d:response>
            <d:href>/remote.php/dav/files/anna/sync/plain.txt</d:href>
            <d:propstat>
              <d:prop><d:getcontentlength/></d:prop>
              <d:status>HTTP/1.1 404 Not Found</d:status>
            </d:propstat>
            <d:propstat>
              <d:prop><d:resourcetype/><d:getetag>"p1"</d:getetag><d:getcontentlength>10</d:getcontentlength></d:prop>
              <d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat>
          </d:response>
        </d:multistatus>
        """;

    [Fact]
    public void Parse_Listing_MapsEveryResponseShape()
    {
        var parsed = MultistatusParser.Parse(RootListing, Prefix);

        Assert.True(parsed.IsSuccess);
        var byPath = parsed.Value.ToDictionary(static e => e.Path.ToString());

        Assert.Equal(4, byPath.Count);
        Assert.Equal(EntryKind.Directory, byPath["sync"].Kind); // the self entry is present too — the scanner filters it out
        Assert.Equal("\"abc123\"", byPath["sync"].ETag);

        var section = byPath["sync/Розділ"]; // href percent-encoded → decoded into RemotePath
        Assert.Equal(EntryKind.Directory, section.Kind);
        Assert.Equal("\"def456\"", section.ETag);

        var pdf = byPath["sync/report 2026.pdf"]; // "?fileid=" is not part of the path
        Assert.Equal(EntryKind.File, pdf.Kind);
        Assert.Equal(20485, pdf.Size);
        Assert.Equal(new DateTimeOffset(2025, 11, 4, 8, 0, 0, TimeSpan.Zero), pdf.ModifiedAt);

        Assert.Equal("\"p1\"", byPath["sync/plain.txt"].ETag); // 404-propstat ignored, the 200 one taken
        Assert.Equal(10, byPath["sync/plain.txt"].Size);
    }

    [Fact]
    public void Parse_HrefOutsidePrefix_FailsWithUnknown()
    {
        var xml = RootListing.Replace("/remote.php/dav/files/anna/", "/remote.php/dav/files/bogdan/");

        var parsed = MultistatusParser.Parse(xml, Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Equal(ErrorKind.Unknown, parsed.Error.Kind); // a foreign tree — configuration error, not emptiness
    }

    [Fact]
    public void Parse_HrefOfNeighbouringAccount_FailsWithUnknown()
    {
        // the prefix trims to ".../anna": ".../anna2/..." is somebody else's tree and may not
        // join this pair's namespace just because the two names start alike
        var xml = $$"""
            <d:multistatus xmlns:d="DAV:"><d:response><d:href>/remote.php/dav/files/anna2/x.txt</d:href>
            <d:propstat><d:prop><d:getetag>"n1"</d:getetag></d:prop>
            <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
            """;

        var parsed = MultistatusParser.Parse(xml, Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Equal(ErrorKind.Unknown, parsed.Error.Kind);
    }

    /// <summary>
    /// An honest 207 describes at least one resource - the thing that was asked about. An answer
    /// without a single record is a broken pipe, not an empty folder: accepted as a tree, it lets
    /// the planner move a healthy local side into the buffer.
    /// </summary>
    [Fact]
    public void Parse_NoResourceRecord_FailsNotEmptyTree()
    {
        const string bare = """<?xml version="1.0"?><d:multistatus xmlns:d="DAV:"/>""";

        var parsed = MultistatusParser.Parse(bare, Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Equal(ErrorKind.Unknown, parsed.Error.Kind);
    }

    /// <summary>
    /// The account login itself written in Cyrillic: the server escapes it in every href of the
    /// body while the configured base address carries it escaped too — the prefix must be decoded
    /// with the same rule as the href, or the whole listing reads as somebody else's tree.
    /// </summary>
    [Fact]
    public void Parse_NonAsciiAccount_ResolvesBothSidesOfThePrefix()
    {
        const string cyrillicPrefix = "/remote.php/dav/files/%D0%90%D0%9D%D0%9D%D0%90/"; // a Cyrillic login, escaped on the wire
        var xml = RootListing.Replace("/remote.php/dav/files/anna/", "/remote.php/dav/files/%D0%90%D0%9D%D0%9D%D0%90/");

        var parsed = MultistatusParser.Parse(xml, cyrillicPrefix);

        Assert.True(parsed.IsSuccess, parsed.IsFailure ? parsed.Error.Message : string.Empty);
        var byPath = parsed.Value.ToDictionary(static e => e.Path.ToString());
        Assert.Equal(4, byPath.Count);
        Assert.Equal(EntryKind.Directory, byPath["sync/Розділ"].Kind); // both account and name segments decoded
        Assert.Equal(EntryKind.File, byPath["sync/report 2026.pdf"].Kind);
    }

    /// <summary>
    /// A name carrying an encoded slash reassembles into extra segments once decoded, so a
    /// dot-dot can walk past the prefix check that ran on the whole href — the impossible tail
    /// is the network's answer, and the port answers answers with a failure, never an exception.
    /// </summary>
    [Fact]
    public void Parse_DecodedDotDotTail_FailsTheListingNotTheCaller()
    {
        var xml = """
            <?xml version="1.0"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/remote.php/dav/files/anna/a%2F..%2Fx.txt</d:href>
                <d:propstat><d:prop><d:getetag>"t1"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var leak = Record.Exception(() => MultistatusParser.Parse(xml, Prefix));
        Assert.Null(leak); // the port speaks results, even to a hostile answer
        var parsed = MultistatusParser.Parse(xml, Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Equal(ErrorKind.Unknown, parsed.Error.Kind);
    }

    /// <summary>
    /// The decoder's documented kindness: a malformed percent escape is not an attack surface,
    /// it stays a literal name segment - the listing keeps working, the odd name is just a name.
    /// Pinned here so a future swap of the decoder cannot silently turn kindness into a refusal.
    /// </summary>
    [Fact]
    public void Parse_MalformedEscape_StaysALiteralName()
    {
        var xml = """
            <?xml version="1.0"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/remote.php/dav/files/anna/bad%zz.txt</d:href>
                <d:propstat><d:prop><d:getetag>"t2"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var parsed = MultistatusParser.Parse(xml, Prefix);

        Assert.True(parsed.IsSuccess);
        Assert.Equal("bad%zz.txt", Assert.Single(parsed.Value).Path.ToString());
    }

    [Fact]
    public void Parse_MalformedXml_FailsWithUnknown()
    {
        var parsed = MultistatusParser.Parse("<d:multistatus><d:response>", Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Equal(ErrorKind.Unknown, parsed.Error.Kind);
    }

    [Fact]
    public void Parse_RootHref_MapsToRootPath()
    {
        var xml = $$"""
            <d:multistatus xmlns:d="DAV:"><d:response><d:href>{{Prefix}}</d:href>
            <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
            <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
            """;

        var parsed = MultistatusParser.Parse(xml, Prefix);

        Assert.True(parsed.IsSuccess);
        Assert.Equal(RemotePath.Root, parsed.Value.Single().Path);
    }

    /// <summary>
    /// A server answer is untrusted input, and a PROPFIND body carrying a DOCTYPE is the XML
    /// denial-of-service shape (entity expansion eating memory). .NET's parser refuses every DTD
    /// by default; this test pins that the refusal survives as an honest failure result - not a
    /// crash, not an entry list built from the expanded entities.
    /// </summary>
    [Fact]
    public void Parse_DtdDoctype_IsRefusedAsInvalidXml()
    {
        var billionLaughs = """
            <?xml version="1.0"?>
            <!DOCTYPE d [ <!ENTITY a "&a;&a;&a;&a;"> ]>
            <d:multistatus xmlns:d="DAV:"><d:response><d:href>/x</d:href></d:response></d:multistatus>
            """;

        var parsed = MultistatusParser.Parse(billionLaughs, Prefix);

        Assert.True(parsed.IsFailure);
        Assert.Contains("not valid XML", parsed.Error.Message, StringComparison.Ordinal);
    }
}
