namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// How the caller's hierarchy rank compares with a target user's, as the role-assignment read model
/// reports it. Serialized by name. Taken from the ranks resolved in the current tenant scope.
/// <para>
/// Open set: a later version may add values. Every property that carries this enum documents that
/// a client must treat a value it does not know as "the caller does not outrank the target".
/// </para>
/// </summary>
public enum UserHierarchyRelation
{
    /// <summary>The target is the caller.</summary>
    Self,

    /// <summary>The caller's rank is strictly above the target's, so the caller may act on them.</summary>
    CallerOutranks,

    /// <summary>The caller and the target have the same rank; acting on a user needs a strictly higher one.</summary>
    SameRank,

    /// <summary>The target's rank is above the caller's.</summary>
    TargetOutranks
}
