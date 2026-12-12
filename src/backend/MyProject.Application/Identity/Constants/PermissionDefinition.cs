namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Describes a single permission with its string value, logical category and scope.
/// </summary>
/// <param name="Value">The permission claim value (e.g. <c>"users.view"</c>).</param>
/// <param name="Category">The logical grouping (e.g. <c>"Users"</c>, <c>"Roles"</c>).</param>
/// <param name="Scope">
/// The scope declared by the category's <see cref="PermissionScopeAttribute"/>; every permission
/// of a category shares it.
/// </param>
public record PermissionDefinition(string Value, string Category, RoleScope Scope);
