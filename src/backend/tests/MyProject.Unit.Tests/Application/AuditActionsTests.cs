using System.Reflection;
using MyProject.Application.Features.Audit;

namespace MyProject.Unit.Tests.Application;

public class AuditActionsTests
{
    [Fact]
    public void All_ContainsEveryActionConstant()
    {
        var constants = typeof(AuditActions)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => f.GetRawConstantValue())
            .OfType<string>()
            .ToList();

        Assert.True(constants.Count > 40);
        Assert.Equal(constants.Order(StringComparer.Ordinal), AuditActions.All.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void All_IsCaseSensitive()
    {
        Assert.Contains(AuditActions.LoginSuccess, AuditActions.All);
        Assert.DoesNotContain("loginsuccess", AuditActions.All);
    }
}
