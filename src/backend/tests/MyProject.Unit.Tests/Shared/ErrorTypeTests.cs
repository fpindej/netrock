using MyProject.Shared;

namespace MyProject.Unit.Tests.Shared;

public class ErrorTypeTests
{
    [Fact]
    public void Validation_ShouldHaveValue0()
    {
        Assert.Equal(0, (int)ErrorType.Validation);
    }

    [Fact]
    public void Unauthorized_ShouldHaveValue1()
    {
        Assert.Equal(1, (int)ErrorType.Unauthorized);
    }

    [Fact]
    public void NotFound_ShouldHaveValue2()
    {
        Assert.Equal(2, (int)ErrorType.NotFound);
    }

    [Fact]
    public void Forbidden_ShouldHaveValue3()
    {
        Assert.Equal(3, (int)ErrorType.Forbidden);
    }

    [Fact]
    public void DependencyFailed_ShouldHaveValue4()
    {
        Assert.Equal(4, (int)ErrorType.DependencyFailed);
    }

    [Fact]
    public void ShouldHaveExactlySixValues()
    {
        var values = Enum.GetValues<ErrorType>();

        Assert.Equal(5, (int)ErrorType.Conflict);
        Assert.Equal(6, values.Length);
    }
}
