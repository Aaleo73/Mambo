using System.Security.Cryptography;
using Mambo.Player.LibMpv;
using Xunit;

namespace Mambo.Player.Tests;

public sealed class VideoQualityShaderTests
{
    [Theory]
    [InlineData("Mambo_Clear.glsl")]
    [InlineData("Mambo_Anime.glsl")]
    public void PublishedShaderMatchesEmbeddedResource(string name)
    {
        using var expected = typeof(LibMpvEngine).Assembly.GetManifestResourceStream("Mambo.Shaders." + name);
        Assert.NotNull(expected);
        using var actual = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "mpv", "shaders", name));
        Assert.True(actual.Length > 0);
        Assert.Equal(SHA256.HashData(expected), SHA256.HashData(actual));
    }
}
