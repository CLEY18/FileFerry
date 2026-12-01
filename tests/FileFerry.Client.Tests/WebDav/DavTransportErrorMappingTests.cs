using System.Net;
using FileFerry.Client.WebDav;
using FileFerry.Core.Domain;

namespace FileFerry.Client.Tests.WebDav;

/// <summary>
/// HTTP answers that mean "a server-side human or process holds this resource" must map to the
/// category the run knows how to lose by: Conflict. Locked (423, Nextcloud's file_lock answers a
/// DELETE or MOVE this way) and Failed Dependency (424, the twin of a blocked batch move) used to
/// fall into Unknown - a dead end that neither retries nor explains, for the one situation where
/// "try again later, someone else is inside" is the honest reading.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DavTransportErrorMappingTests
{
    [Theory]
    [InlineData(HttpStatusCode.Locked)]
    [InlineData(HttpStatusCode.FailedDependency)]
    public void LockAndFailedDependency_MapToConflict_NotUnknown(HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status);

        var error = DavTransport.ToSyncError("DELETE", "Docs/a.txt", response);

        Assert.Equal(ErrorKind.Conflict, error.Kind);
    }
}
