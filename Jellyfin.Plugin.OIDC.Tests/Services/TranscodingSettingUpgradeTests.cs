using System.IO;
using System.Xml.Serialization;
using Jellyfin.Plugin.OIDC.Configuration;
using Xunit;

namespace Jellyfin.Plugin.OIDC.Tests.Services;

public class TranscodingSettingUpgradeTests
{
    private static readonly XmlSerializer Serializer = new(typeof(RoleMapping));

    private static RoleMapping Load(string elements)
        => (RoleMapping)Serializer.Deserialize(new StringReader($"<RoleMapping>{elements}</RoleMapping>"))!;

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void OldSingleSetting_AppliesToBothFlags(string saved, bool expected)
    {
        var mapping = Load($"<EnableTranscoding>{saved}</EnableTranscoding>");

        Assert.Equal(expected, mapping.EnableTranscodeAudio);
        Assert.Equal(expected, mapping.EnableTranscodeVideo);
    }

    [Fact]
    public void SavedMapping_RoundTripsTheSplitFlags_WithoutTheOldElement()
    {
        using var writer = new StringWriter();
        Serializer.Serialize(writer, new RoleMapping { EnableTranscodeAudio = true, EnableTranscodeVideo = false });
        var xml = writer.ToString();

        var reloaded = (RoleMapping)Serializer.Deserialize(new StringReader(xml))!;

        Assert.DoesNotContain("<EnableTranscoding", xml);
        Assert.True(reloaded.EnableTranscodeAudio);
        Assert.False(reloaded.EnableTranscodeVideo);
    }

    [Fact]
    public void OldSettingInJson_IsHonoured()
    {
        var mapping = System.Text.Json.JsonSerializer.Deserialize<RoleMapping>("""{"EnableTranscoding":false}""")!;

        Assert.False(mapping.EnableTranscodeAudio);
        Assert.False(mapping.EnableTranscodeVideo);
    }
}
