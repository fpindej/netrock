using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// The inclusive range of ranks the caller may give a custom role. The upper bound is one below the
/// lower of the caller's own rank and the lowest built-in platform role rank.
/// </summary>
public class RankRangeResponse
{
    /// <summary>
    /// The lowest allowed rank, always 0.
    /// </summary>
    public int Min { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The highest allowed rank.
    /// </summary>
    public int Max { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether max comes from the lowest built-in platform role rank (the custom role rank ceiling) rather than
    /// from the caller's own rank.
    /// </summary>
    public bool LimitedByCeiling { [UsedImplicitly] get; [UsedImplicitly] init; }
}
