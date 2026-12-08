// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Bicep.Core.SemanticVersioning;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Bicep.Core.UnitTests.SemanticVersioning;

[TestClass]
public class StrictSemVerTests
{
    [TestMethod]
    [DataRow("0.6.0")]
    [DataRow("0.33.1")]
    [DataRow("1.0.0")]
    [DataRow("0.1.8-preview")]
    [DataRow("1.2.3-rc.1+build.42")]
    public void TryParse_ValidStrictSemVer_ReturnsTrue(string value)
    {
        StrictSemVer.TryParse(value, out var parsed).Should().BeTrue();
        parsed.Should().NotBeNull();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("latest")]
    [DataRow("v1.0.0")]
    [DataRow("1.0")]
    [DataRow("01.0.0")]
    [DataRow("2025-01-01")]
    public void TryParse_NonStrictSemVer_ReturnsFalse(string? value)
    {
        StrictSemVer.TryParse(value, out var parsed).Should().BeFalse();
        parsed.Should().BeNull();
    }

    [TestMethod]
    public void GetNewerVersions_IgnoresNonSemVerTags_AndOrdersDescending()
    {
        var result = StrictSemVer.GetNewerVersions(
            ["latest", "0.5.0", "0.6.0", "0.6.1", "v0.9.0", "0.10.0-preview", "0.10.0", "not-a-version"],
            "0.6.0");

        result.Should().Equal("0.10.0", "0.10.0-preview", "0.6.1");
    }

    [TestMethod]
    public void GetNewerVersions_NonSemVerCurrent_ReturnsEmpty()
    {
        StrictSemVer.GetNewerVersions(["1.0.0", "2.0.0"], "latest").Should().BeEmpty();
    }

    [TestMethod]
    public void ParseAndSortAscending_IgnoresNonSemVerTags_AndOrdersAscending()
    {
        var result = StrictSemVer.ParseAndSortAscending(
            ["1.0.0", "latest", "0.1.8-preview", "0.2.0-preview", "v2.0.0", "0.1.9-preview"]);

        result.Select(x => x.Version).Should().Equal("0.1.8-preview", "0.1.9-preview", "0.2.0-preview", "1.0.0");
    }

    [TestMethod]
    public void TryComparePrecedence_ComparesPrereleaseAndStable()
    {
        StrictSemVer.TryComparePrecedence("0.1.8-preview", "0.1.8", out var cmp1).Should().BeTrue();
        cmp1.Should().BeLessThan(0);

        StrictSemVer.TryComparePrecedence("1.0.0+build1", "1.0.0+build2", out var cmp2).Should().BeTrue();
        cmp2.Should().Be(0);

        StrictSemVer.TryComparePrecedence("latest", "1.0.0", out _).Should().BeFalse();
    }
}
