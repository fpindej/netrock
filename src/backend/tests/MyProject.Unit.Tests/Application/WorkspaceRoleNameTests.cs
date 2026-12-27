using MyProject.Application.Tenancy.Roles;

namespace MyProject.Unit.Tests.Application;

public class WorkspaceRoleNameTests
{
    [Theory]
    [InlineData("Support", "Support", "SUPPORT")]
    [InlineData("  support\t", "support", "SUPPORT")]
    [InlineData("ＳＵＰＰＯＲＴ", "ＳＵＰＰＯＲＴ", "SUPPORT")]
    [InlineData("Cafe\u0301", "Caf\u00e9", "CAF\u00c9")]
    [InlineData("Team Lead", "Team Lead", "TEAM LEAD")]
    public void TryNormalize_ValidName_TrimsComposesAndFoldsLookup(string value, string display, string normalized)
    {
        Assert.True(WorkspaceRoleName.TryNormalize(value, out var actualDisplay, out var actualNormalized));
        Assert.Equal((display, normalized), (actualDisplay, actualNormalized));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Line\nBreak")]
    [InlineData("Para\u2029graph")]
    public void TryNormalize_UnusableName_IsRejected(string? value)
    {
        Assert.False(WorkspaceRoleName.TryNormalize(value, out var display, out var normalized));
        Assert.Null(display);
        Assert.Null(normalized);
    }

    // Built at run time: attribute metadata would replace a lone surrogate before the test sees it.
    [Theory]
    [InlineData("Lone", '\ud800')]
    [InlineData("Lone", '\udc00')]
    public void TryNormalize_LoneSurrogate_IsRejected(string prefix, char surrogate)
    {
        Assert.False(WorkspaceRoleName.TryNormalize(prefix + surrogate, out _, out _));
        Assert.False(WorkspaceRoleName.TryNormalize(surrogate + prefix, out _, out _));
    }

    [Fact]
    public void TryNormalize_LengthIsCheckedAfterTrimming()
    {
        var longest = new string('x', WorkspaceRoleName.MaxLength);

        Assert.True(WorkspaceRoleName.TryNormalize($"  {longest}  ", out _, out _));
        Assert.False(WorkspaceRoleName.TryNormalize(longest + "x", out _, out _));
    }
}
