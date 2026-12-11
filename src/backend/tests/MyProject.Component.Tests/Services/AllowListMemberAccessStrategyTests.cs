using Fluid;
using MyProject.Application.Features.Email.Models;
using MyProject.Infrastructure.Features.Email.Services;

namespace MyProject.Component.Tests.Services;

public class AllowListMemberAccessStrategyTests
{
    private const string Secret = "top-secret";

    private static readonly FluidParser Parser = new();
    private readonly TemplateOptions _options = FluidEmailTemplateRenderer.CreateOptions();

    private static string Render(string source, TemplateContext context)
    {
        Assert.True(Parser.TryParse(source, out var template, out var error), error);
        return template.Render(context);
    }

    /// <summary>
    /// Creates a context over an allowed model with unlisted values exposed as <c>other</c> (a record),
    /// <c>plain</c> (a class with a custom ToString), <c>list</c> and <c>dict</c>.
    /// </summary>
    private static TemplateContext CreateContextWithUnlistedValues(TemplateOptions options)
    {
        var context = new TemplateContext(new VerifyEmailModel("https://example.com/v"), options);
        context.SetValue("other", new UnregisteredModel(Secret));
        context.SetValue("plain", new UnregisteredClass());
        context.SetValue("list", new List<UnregisteredModel> { new(Secret), new(Secret) });
        context.SetValue("dict", new Dictionary<string, object> { ["k"] = new UnregisteredModel(Secret) });
        return context;
    }

    #region Configuration

    [Fact]
    public void RendererOptions_UseAllowListStrategy()
    {
        Assert.IsType<AllowListMemberAccessStrategy>(_options.MemberAccessStrategy);
    }

    [Fact]
    public void RendererOptions_AllowEveryEmailModelType()
    {
        var modelTypes = EmailModelTypes();
        var strategy = Assert.IsType<AllowListMemberAccessStrategy>(_options.MemberAccessStrategy);

        Assert.NotEmpty(modelTypes);
        Assert.All(modelTypes, t => Assert.Contains(t, (IEnumerable<Type>)strategy.AllowedTypes));
    }

    [Fact]
    public void EmailModels_ExposeOnlyStringProperties()
    {
        var properties = EmailModelTypes()
            .SelectMany(t => t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            .ToList();

        Assert.NotEmpty(properties);
        Assert.All(properties, p => Assert.True(
            p.PropertyType == typeof(string),
            $"{p.DeclaringType?.Name}.{p.Name} is {p.PropertyType.Name}; complex members need an allow-list review"));
    }

    [Fact]
    public void Strategy_CopiesAllowedTypes()
    {
        var types = new HashSet<Type> { typeof(VerifyEmailModel) };
        var strategy = new AllowListMemberAccessStrategy(types);

        types.Add(typeof(UnregisteredModel));

        Assert.DoesNotContain(typeof(UnregisteredModel), (IEnumerable<Type>)strategy.AllowedTypes);
        Assert.Null(strategy.GetAccessor(typeof(UnregisteredModel), "secret", StringComparers.SnakeCase));
    }

    [Fact]
    public void Strategy_ReturnsNoAccessorForTypesOutsideAllowList()
    {
        var strategy = new AllowListMemberAccessStrategy([typeof(VerifyEmailModel)]);

        Assert.NotNull(strategy.GetAccessor(typeof(VerifyEmailModel), "verify_url", StringComparers.SnakeCase));
        Assert.Null(strategy.GetAccessor(typeof(UnregisteredModel), "secret", StringComparers.SnakeCase));
    }

    #endregion

    #region RendererOptions

    [Fact]
    public void AllowedModel_MemberResolvesBySnakeCaseName()
    {
        var context = new TemplateContext(new VerifyEmailModel("https://example.com/v"), _options);

        Assert.Equal("[https://example.com/v]", Render("[{{ verify_url }}]", context));
    }

    [Fact]
    public void UnregisteredRootModel_RendersEmpty()
    {
        var context = new TemplateContext(new UnregisteredModel(Secret), _options);

        Assert.Equal("[][]", Render("[{{ secret }}][{{ Secret }}]", context));
    }

    [Theory]
    [InlineData("[{{ other }}]", "[]")]
    [InlineData("[{{ other.secret }}]", "[]")]
    [InlineData("[{{ other | append: '' }}]", "[]")]
    [InlineData("[{{ other | json }}]", "[null]")]
    [InlineData("[{{ plain }}]", "[]")]
    [InlineData("[{{ plain | json }}]", "[null]")]
    [InlineData("[{{ list }}]", "[]")]
    [InlineData("[{{ list | first }}]", "[]")]
    [InlineData("[{{ list | size }}]", "[0]")]
    [InlineData("[{{ list | json }}]", "[null]")]
    [InlineData("[{{ list | map: 'secret' | json }}]", "[[]]")]
    [InlineData("[{% for x in list %}<{{ x.secret }}|{{ x }}>{% endfor %}]", "[]")]
    [InlineData("[{{ dict }}]", "[]")]
    [InlineData("[{{ dict.k }}]", "[]")]
    [InlineData("[{{ dict | json }}]", "[null]")]
    public void RendererOptions_UnlistedValues_RenderAsNil(string source, string expected)
    {
        var context = CreateContextWithUnlistedValues(_options);

        var output = Render(source, context);

        Assert.Equal(expected, output);
        Assert.DoesNotContain(Secret, output);
    }

    #endregion

    #region StrategyOnly

    // Exercises the strategy without the value converter, so member access is proven to be
    // denied on its own: objects reach the filters and loops, but none of their members do.
    [Theory]
    [InlineData("[{{ other.secret }}]", "[]")]
    [InlineData("[{{ other | json }}]", "[{}]")]
    [InlineData("[{{ list | json }}]", "[[{},{}]]")]
    [InlineData("[{{ list | map: 'secret' | join: ',' }}]", "[,]")]
    [InlineData("[{% for x in list %}<{{ x.secret }}>{% endfor %}]", "[<><>]")]
    [InlineData("[{{ dict | json }}]", "[{\"k\":{}}]")]
    public void StrategyOnly_UnlistedMembers_AreNotReadable(string source, string expected)
    {
        var options = new TemplateOptionsBuilder()
            .WithModelNamesComparer(StringComparers.SnakeCase)
            .WithMemberAccessStrategy(() => new AllowListMemberAccessStrategy([typeof(VerifyEmailModel)]))
            .Build();
        var context = CreateContextWithUnlistedValues(options);

        var output = Render(source, context);

        Assert.Equal(expected, output);
        Assert.DoesNotContain(Secret, output);
    }

    #endregion

    private static List<Type> EmailModelTypes() =>
        typeof(VerifyEmailModel).Assembly.GetExportedTypes()
            .Where(t => t.Namespace == typeof(VerifyEmailModel).Namespace)
            .ToList();

    /// <summary>
    /// A record that is deliberately not on the renderer's allow-list. Its generated ToString prints every property.
    /// </summary>
    public record UnregisteredModel(string Secret);

    /// <summary>
    /// A class that is deliberately not on the renderer's allow-list and leaks through ToString.
    /// </summary>
    public class UnregisteredClass
    {
        /// <summary>Gets the secret value.</summary>
        public string Value { get; } = Secret;

        /// <inheritdoc />
        public override string ToString() => Value;
    }
}
