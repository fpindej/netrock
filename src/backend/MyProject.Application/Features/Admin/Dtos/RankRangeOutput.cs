namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// The inclusive range of ranks the caller may give a custom role: at least <paramref name="Min"/>
/// and at most <paramref name="Max"/>, which is one below the lower of the caller's own rank and the
/// custom role rank ceiling (the lowest built-in platform role rank).
/// </summary>
/// <param name="Min">The lowest allowed rank, always <c>0</c>.</param>
/// <param name="Max">The highest allowed rank.</param>
/// <param name="LimitedByCeiling">
/// Whether <paramref name="Max"/> comes from the custom role rank ceiling rather than from the caller's
/// own rank, so a client can explain which bound applies.
/// </param>
public record RankRangeOutput(int Min, int Max, bool LimitedByCeiling);
