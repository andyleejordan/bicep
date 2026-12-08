// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Bicep.Core.Dependencies;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Bicep.Core.UnitTests.Dependencies;

[TestClass]
public class CdnCliReleaseProviderTests
{
    [TestMethod]
    public async Task ListReleasesAsync_ParsesAndOrdersReleasesAscending_IgnoringDraftsAndNonSemVer()
    {
        var payload = """
            [
              { "tag_name": "v0.33.93", "published_at": "2025-02-20T00:00:00Z", "draft": false },
              { "tag_name": "v0.34.0-draft", "published_at": "2025-03-01T00:00:00Z", "draft": true },
              { "tag_name": "nightly", "published_at": "2025-03-02T00:00:00Z", "draft": false },
              { "tag_name": "v0.33.1", "published_at": "2025-01-15T00:00:00Z", "draft": false },
              { "tag_name": "v0.34.44", "draft": false }
            ]
            """;

        using var httpClient = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.OK, payload));
        var provider = new CdnCliReleaseProvider(httpClient);

        var result = await provider.ListReleasesAsync(CancellationToken.None);

        result.Error.Should().BeNull();
        result.Releases.Select(r => r.Version).Should().Equal("0.33.1", "0.33.93", "0.34.44");
        result.Releases[0].PublishedAt.Should().Be(DateTimeOffset.Parse("2025-01-15T00:00:00Z"));
        result.Releases[1].PublishedAt.Should().Be(DateTimeOffset.Parse("2025-02-20T00:00:00Z"));
        result.Releases[2].PublishedAt.Should().BeNull();
    }

    [TestMethod]
    public async Task ListReleasesAsync_HttpFailure_ReturnsCliReleaseLookupFailed()
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.ServiceUnavailable, "unavailable"));
        var provider = new CdnCliReleaseProvider(httpClient);

        var result = await provider.ListReleasesAsync(CancellationToken.None);

        result.Releases.Should().BeEmpty();
        result.Error.Should().NotBeNull();
        result.Error!.Code.Should().Be(DependencyErrorCodes.CliReleaseLookupFailed);
    }

    [TestMethod]
    public void BuildDownloadUrl_MapsAllSupportedPlatforms()
    {
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.Windows, Architecture.X64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-win-x64.exe");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.Windows, Architecture.Arm64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-win-arm64.exe");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.Linux, Architecture.X64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-linux-x64");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.Linux, Architecture.Arm64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-linux-arm64");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.OSX, Architecture.X64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-osx-x64");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.OSX, Architecture.Arm64)
            .Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-osx-arm64");
        CdnCliReleaseProvider.BuildDownloadUrl("0.33.1", OSPlatform.Linux, Architecture.S390x)
            .Should().BeNull();
    }

    [TestMethod]
    public async Task ReleaseExistsAsync_SendsHeadRequestToDownloadUrl()
    {
        HttpRequestMessage? captured = null;
        using var okClient = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.OK, string.Empty, req => captured = req));
        var okProvider = new CdnCliReleaseProvider(okClient);

        (await okProvider.ReleaseExistsAsync("0.28.1", CancellationToken.None)).Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Head);
        captured.RequestUri!.ToString().Should().Be(okProvider.GetDownloadUrl("0.28.1"));

        using var notFoundClient = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.NotFound, string.Empty));
        var notFoundProvider = new CdnCliReleaseProvider(notFoundClient);
        (await notFoundProvider.ReleaseExistsAsync("0.28.1", CancellationToken.None)).Should().BeFalse();
    }

    private sealed class StubHttpMessageHandler(HttpStatusCode statusCode, string body, Action<HttpRequestMessage>? onRequest = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest?.Invoke(request);
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
