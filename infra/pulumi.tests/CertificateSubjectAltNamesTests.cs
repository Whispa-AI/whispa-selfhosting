using Whispa.Aws.Pulumi.Components;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Certificate SANs must cover both the API subdomain and the www CNAME that
/// DnsStack creates so HTTPS redirects from www.&lt;domain&gt; succeed without a
/// certificate mismatch warning.
/// </summary>
public class CertificateSubjectAltNamesTests
{
    [Fact]
    public void Includes_Api_And_Www_When_Domain_Has_No_Www_Prefix()
    {
        var sans = CertificateStack.BuildSubjectAlternativeNames("app.example.com", "api.app.example.com");

        Assert.Equal(new[] { "api.app.example.com", "www.app.example.com" }, sans);
    }

    [Fact]
    public void Includes_Www_Only_When_Api_Matches_Domain()
    {
        var sans = CertificateStack.BuildSubjectAlternativeNames("app.example.com", "app.example.com");

        Assert.Equal(new[] { "www.app.example.com" }, sans);
    }

    [Fact]
    public void Includes_Www_Only_When_Api_Is_Unset()
    {
        var sans = CertificateStack.BuildSubjectAlternativeNames("app.example.com", null);

        Assert.Equal(new[] { "www.app.example.com" }, sans);
    }

    [Fact]
    public void Omits_Double_Www_When_Domain_Already_Starts_With_Www()
    {
        var sans = CertificateStack.BuildSubjectAlternativeNames("www.example.com", "api.example.com");

        Assert.Equal(new[] { "api.example.com" }, sans);
    }
}
