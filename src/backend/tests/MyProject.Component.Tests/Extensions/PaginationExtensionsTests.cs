using MyProject.Infrastructure.Persistence.Exceptions;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Component.Tests.Extensions;

public class PaginationExtensionsTests
{
    [Theory]
    [InlineData(1_073_741_825, 2)] // 2^31 would wrap to a negative offset.
    [InlineData(1_073_741_825, 4)] // 2^32 would wrap to the first page.
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Paginate_OffsetOutsideSkipRange_ReturnsEmpty(int page, int size)
    {
        var query = Enumerable.Range(1, 10).AsQueryable();

        Assert.Empty(query.Paginate(page, size));
    }

    [Fact]
    public void Paginate_CapsSizeBeforeCalculatingOffset()
    {
        var query = Enumerable.Range(1, 250).AsQueryable();

        Assert.Equal(Enumerable.Range(101, 100), query.Paginate(2, int.MaxValue));
    }

    [Theory]
    [InlineData(0, 1, "pageNumber")]
    [InlineData(1, 0, "pageSize")]
    public void Paginate_InvalidDimensions_StillRejectsInput(int page, int size, string parameter)
    {
        var query = Enumerable.Empty<int>().AsQueryable();

        var error = Assert.Throws<PaginationException>(() => query.Paginate(page, size));

        Assert.Equal(parameter, error.ParamName);
    }
}
