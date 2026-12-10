using BaryoDev.Umbraco.Pwa.Services;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Tests;

public sealed class PwaMediaIconSourceTests
{
    [Fact]
    public void A_plain_string_is_the_file_path()
    {
        PwaMediaIconSource.FilePath("  /media/abc123/logo.png  ").ShouldBe("/media/abc123/logo.png");
    }

    [Fact]
    public void Image_cropper_JSON_gives_its_src_member()
    {
        PwaMediaIconSource.FilePath("""{"src":"/media/abc123/logo.png","crops":[]}""")
            .ShouldBe("/media/abc123/logo.png");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not json")]
    [InlineData("""{"crops":[]}""")]
    [InlineData("""{"src":42}""")]
    public void A_value_without_a_usable_path_gives_none(string value)
    {
        PwaMediaIconSource.FilePath(value).ShouldBeNull();
    }

    [Theory]
    [InlineData("../logo.png", true)]
    [InlineData("abc/../logo.png", true)]
    [InlineData("abc\\..\\logo.png", true)]
    [InlineData("abc/logo..final.png", false)]
    [InlineData("abc/..logo.png", false)]
    [InlineData("abc/logo.png", false)]
    public void Only_a_path_with_a_dot_dot_segment_is_refused(string path, bool refused)
    {
        PwaMediaIconSource.HasParentSegment(path).ShouldBe(refused);
    }
}
