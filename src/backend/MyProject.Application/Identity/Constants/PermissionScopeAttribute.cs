namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Declares the <see cref="RoleScope"/> of every permission in a nested permission class of
/// <see cref="AppPermissions"/>. Required on each nested class: there is no default scope, and
/// permission discovery fails when a class lacks the attribute.
/// </summary>
/// <param name="scope">The scope of every permission declared in the class.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PermissionScopeAttribute(RoleScope scope) : Attribute
{
    /// <summary>
    /// The scope of every permission declared in the class.
    /// </summary>
    public RoleScope Scope { get; } = scope;
}
