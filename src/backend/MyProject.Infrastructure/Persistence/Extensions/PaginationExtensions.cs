using MyProject.Infrastructure.Persistence.Exceptions;
using MyProject.Shared;

namespace MyProject.Infrastructure.Persistence.Extensions;

/// <summary>
/// Provides extension methods for implementing pagination on IQueryable collections
/// </summary>
public static class PaginationExtensions
{
    /// <summary>
    /// The largest page <see cref="Paginate{T}"/> returns. A larger page size is reduced to it.
    /// </summary>
    private const int MaxPageSize = 100;

    /// <summary>
    /// Applies pagination to an IQueryable collection
    /// </summary>
    /// <typeparam name="T">The type of elements in the collection</typeparam>
    /// <param name="ts">The IQueryable collection to paginate</param>
    /// <param name="pageNumber">The page number to retrieve (1-based indexing)</param>
    /// <param name="pageSize">The number of items per page (maximum 100)</param>
    /// <returns>The requested page, or an empty query when the offset exceeds the range supported by Skip.</returns>
    /// <exception cref="PaginationException">Thrown when page number is less than or equal to 0, or when page size is less than or equal to 0</exception>
    public static IQueryable<T> Paginate<T>(this IQueryable<T> ts, int pageNumber, int pageSize)
    {
        return GetPageWindow(pageNumber, pageSize) is { } window
            ? ts.Skip(window.Offset).Take(window.Size)
            : ts.Take(0);
    }

    /// <summary>
    /// Validates and caps page dimensions. An offset outside the range of Queryable.Skip
    /// represents an unreachable page, never a wrapped offset into earlier results.
    /// </summary>
    internal static (int Offset, int Size)? GetPageWindow(int pageNumber, int pageSize)
    {
        if (pageNumber <= 0) throw new PaginationException(nameof(pageNumber), ErrorMessages.Pagination.InvalidPage.Message);

        pageSize = pageSize switch
        {
            <= 0 => throw new PaginationException(nameof(pageSize), ErrorMessages.Pagination.InvalidPageSize.Message),
            > MaxPageSize => MaxPageSize,
            _ => pageSize
        };

        var offset = (pageNumber - 1L) * pageSize;
        return offset > int.MaxValue ? null : ((int)offset, pageSize);
    }
}
