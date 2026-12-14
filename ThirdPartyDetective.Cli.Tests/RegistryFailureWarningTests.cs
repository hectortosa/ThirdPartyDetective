using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ThirdPartyDetective.Cli.Services;
using ThirdPartyDetective.Cli.Services.Registry;
using ThirdPartyDetective.Cli.Tests.Infrastructure;

namespace ThirdPartyDetective.Cli.Tests;

// A registry failure leaves a license unresolved, so the log says which request
// failed and how. A 404 is an answer (no such version or archive), not a failure.
public class RegistryFailureWarningTests
{
    private static readonly ISpdxLicenseList LicenseList = new BundledSpdxLicenseList();

    private static LicenseTextDetector Detector() =>
        new(new HttpClient(FakeHttpHandler.Empty()), new LicenseMatcher(LicenseList), NullLogger<LicenseTextDetector>.Instance);

    private static ILogger<T> Logger<T>(CapturingLoggerProvider logs) => new Logger<T>(new LoggerFactory([logs]));

    private static FakeHttpHandler Answering(string url, HttpStatusCode status) =>
        FakeHttpHandler.Empty().FailFirst(url, status, times: 1);

    private static IEnumerable<string> Warnings(CapturingLoggerProvider logs) =>
        logs.Lines.Where(line => line.StartsWith("Warning:", StringComparison.Ordinal));

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Warning: NuGet license lookup failed for Pkg@1.0.0: HTTP 503")]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task NuGet(HttpStatusCode status, string? expected)
    {
        var logs = new CapturingLoggerProvider();
        var http = Answering("https://api.nuget.org/v3/registration5-gz-semver2/pkg/1.0.0.json", status);
        var lookup = new NuGetLicenseLookup(new HttpClient(http), Detector(), Logger<NuGetLicenseLookup>(logs));

        Assert.Null(await lookup.LookupLicenseAsync("Pkg", "1.0.0"));
        Assert.Equal(expected == null ? [] : [expected], Warnings(logs));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "Warning: npm license lookup failed for pkg@1.0.0: HTTP 429")]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task Npm(HttpStatusCode status, string? expected)
    {
        var logs = new CapturingLoggerProvider();
        var http = Answering("https://registry.npmjs.org/pkg/1.0.0", status);
        var lookup = new NpmLicenseLookup(new HttpClient(http), Detector(), LicenseList, Logger<NpmLicenseLookup>(logs));

        Assert.Null(await lookup.LookupLicenseAsync("pkg", "1.0.0"));
        Assert.Equal(expected == null ? [] : [expected], Warnings(logs));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "Warning: PyPI license lookup failed for pkg@1.0.0: HTTP 502")]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task PyPI(HttpStatusCode status, string? expected)
    {
        var logs = new CapturingLoggerProvider();
        var http = Answering("https://pypi.org/pypi/pkg/1.0.0/json", status);
        var lookup = new PyPiLicenseLookup(new HttpClient(http), Detector(), LicenseList, Logger<PyPiLicenseLookup>(logs));

        Assert.Null(await lookup.LookupLicenseAsync("pkg", "1.0.0"));
        Assert.Equal(expected == null ? [] : [expected], Warnings(logs));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Warning: Could not download https://api.nuget.org/v3-flatcontainer/pkg/1.0.0/pkg.1.0.0.nupkg: HTTP 503")]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task Package_archive(HttpStatusCode status, string? expected)
    {
        const string url = "https://api.nuget.org/v3-flatcontainer/pkg/1.0.0/pkg.1.0.0.nupkg";
        var logs = new CapturingLoggerProvider();

        Assert.Null(await PackageArchive.DownloadAsync(new HttpClient(Answering(url, status)), url, Logger<RegistryFailureWarningTests>(logs), CancellationToken.None));
        Assert.Equal(expected == null ? [] : [expected], Warnings(logs));
    }
}
