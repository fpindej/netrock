using System.Collections.Frozen;
using Fluid;

namespace MyProject.Infrastructure.Features.Email.Services;

/// <summary>
/// A Fluid member access strategy that only resolves public members of an explicit set of types.
/// Fluid 3 removed the strict allow-list from <see cref="DefaultMemberAccessStrategy"/>, which now
/// reads the public members of any object reachable from the model. This strategy restores
/// deny-by-default for member access: for any type outside the allow-list it returns no accessor,
/// so <c>{{ obj.member }}</c>, <c>map</c>, <c>where</c> and the <c>json</c> filter see nothing.
/// </summary>
/// <remarks>
/// This only governs member access. It does not stop an object from being written through its
/// <c>ToString()</c> (for example <c>{{ obj }}</c>); <see cref="FluidEmailTemplateRenderer.CreateOptions"/>
/// pairs it with a value converter that turns unlisted values into nil to close that path.
/// Matching is on the exact runtime type, so derived types must be allowed individually.
/// Allowed types are resolved by the base strategy, which also caches the reflected accessors.
/// </remarks>
internal sealed class AllowListMemberAccessStrategy : DefaultMemberAccessStrategy
{
    /// <summary>
    /// Initializes a new instance of <see cref="AllowListMemberAccessStrategy"/>.
    /// </summary>
    /// <param name="allowedTypes">The types whose public members templates may read. The set is copied.</param>
    public AllowListMemberAccessStrategy(IEnumerable<Type> allowedTypes)
    {
        AllowedTypes = allowedTypes.ToFrozenSet();
    }

    /// <summary>
    /// Gets the immutable set of types whose public members templates may read.
    /// </summary>
    public FrozenSet<Type> AllowedTypes { get; }

    /// <inheritdoc />
    public override MemberAccessor? GetAccessor(Type type, string name, StringComparer stringComparer)
    {
        return AllowedTypes.Contains(type)
            ? base.GetAccessor(type, name, stringComparer)
            : null;
    }
}
