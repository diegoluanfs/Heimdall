using Heimdall.Host.Security;
using Xunit;

namespace Heimdall.Tests;

public class SettingsTests
{
    private const string Local = "Host=localhost;Database=iam;Username=dev;SSL Mode=Disable";
    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("https://auth.example.com/path")]
    [InlineData("https://auth.example.com/?anything")]
    [InlineData("https://user:password@auth.example.com/")]
    public void RejectsUntrustedIssuer(string issuer)
    {
        Assert.Throws<InvalidOperationException>(() => new IamSettings { Issuer = issuer }.Validate(true, Local));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public void RejectsUnsafeTokenLifetime(int minutes)
    {
        Assert.Throws<InvalidOperationException>(() => new IamSettings { Issuer = "https://localhost/", AccessMinutes = minutes }.Validate(true, Local));
    }

    [Fact]
    public void RemoteRejectsPlaintextDatabase()
    {
        Assert.Throws<InvalidOperationException>(() => new IamSettings { Issuer = "https://auth.example.com/" }.Validate(false, Local));
    }

    [Fact]
    public void RemoteRejectsMissingPersistentKeys()
    {
        Assert.Throws<InvalidOperationException>(() => new IamSettings { Issuer = "https://auth.example.com/" }.Validate(false,
            "Host=db.example.com;Database=iam;Username=dev;SSL Mode=VerifyFull"));
    }

    [Fact]
    public void ValidLocalSettings()
    {
        var result = new IamSettings { Issuer = "https://localhost:7443/", AllowDevelopmentKeys = true }.Validate(true, Local);
        Assert.Equal("localhost", result.Host);
    }
}
