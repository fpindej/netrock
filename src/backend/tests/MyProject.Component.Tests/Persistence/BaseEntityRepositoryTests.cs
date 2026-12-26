using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Domain.Entities;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Configurations;
using MyProject.Infrastructure.Persistence.Interceptors;
using MyProject.Shared;

namespace MyProject.Component.Tests.Persistence;

/// <summary>Exercises the template repository, query filter and audit interceptor against PostgreSQL.</summary>
public class BaseEntityRepositoryTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly Guid _actor = Guid.NewGuid();

    [PostgresFact]
    public async Task GetById_Existing_ReturnsDetachedUnlessTrackingRequested()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);

        var detached = await db.Repository.GetByIdAsync(id);
        Assert.NotNull(detached);
        Assert.Equal(id, detached.Id);
        Assert.Empty(db.ChangeTracker.Entries<Item>());

        var tracked = await db.Repository.GetByIdAsync(id, asTracking: true);
        Assert.NotNull(tracked);
        Assert.Equal(id, tracked.Id);
        Assert.Same(tracked, Assert.Single(db.ChangeTracker.Entries<Item>()).Entity);
    }

    [PostgresFact]
    public async Task GetById_NonExistent_ReturnsNull()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();

        Assert.Null(await db.Repository.GetByIdAsync(Guid.NewGuid()));
    }

    [PostgresFact]
    public async Task GetById_SoftDeleted_ExcludesRowInBothTrackingModes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);
        var item = await db.Set<Item>().SingleAsync();
        item.SoftDelete();
        await db.SaveChangesAsync();

        Assert.Null(await db.Repository.GetByIdAsync(id));
        Assert.Null(await db.Repository.GetByIdAsync(id, asTracking: true));
    }

    [PostgresFact]
    public async Task Add_Valid_PersistsIdentityAndAuditFields()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var item = new Item { Name = "Created" };

        var result = await db.Repository.AddAsync(item);
        Assert.True(result.IsSuccess);
        Assert.Same(item, result.Value);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.Set<Item>().SingleAsync();
        Assert.NotEqual(Guid.Empty, stored.Id);
        Assert.Equal(item.Id, stored.Id);
        Assert.Equal("Created", stored.Name);
        Assert.Equal(_actor, stored.CreatedBy);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, stored.CreatedAt);
        Assert.Null(stored.UpdatedAt);
        Assert.False(stored.IsDeleted);
    }

    [PostgresFact]
    public async Task Update_DetachedItem_PreservesCreationAndStampsUpdate()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);
        var item = await db.Repository.GetByIdAsync(id);
        Assert.NotNull(item);
        var createdAt = item.CreatedAt;
        _clock.Advance(TimeSpan.FromMinutes(1));

        item.Name = "Edited";
        db.Repository.Update(item);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.Set<Item>().SingleAsync();
        Assert.Equal("Edited", stored.Name);
        Assert.Equal(createdAt, stored.CreatedAt);
        Assert.Equal(_actor, stored.UpdatedBy);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, stored.UpdatedAt);
    }

    [PostgresFact]
    public async Task SoftDelete_Existing_HidesRowAndStampsDeletion()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True((await db.Repository.SoftDeleteAsync(id)).IsSuccess);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.False(await db.Repository.ExistsAsync(x => x.Id == id));
        Assert.Empty(await db.Repository.GetAllAsync(1, 5));
        var stored = await db.Set<Item>().IgnoreQueryFilters().SingleAsync();
        Assert.True(stored.IsDeleted);
        Assert.Equal(_actor, stored.DeletedBy);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, stored.DeletedAt);
        Assert.Equal(ErrorMessages.Entity.NotFound, (await db.Repository.SoftDeleteAsync(id)).Error);
    }

    [PostgresFact]
    public async Task Restore_SoftDeleted_ClearsDeletionAndMakesRowVisible()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);
        Assert.True((await db.Repository.SoftDeleteAsync(id)).IsSuccess);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True((await db.Repository.RestoreAsync(id)).IsSuccess);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.Repository.GetByIdAsync(id);
        Assert.NotNull(stored);
        Assert.False(stored.IsDeleted);
        Assert.Null(stored.DeletedAt);
        Assert.Null(stored.DeletedBy);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, stored.UpdatedAt);
        Assert.Equal(ErrorMessages.Entity.NotDeleted, (await db.Repository.RestoreAsync(id)).Error);
    }

    [PostgresFact]
    public async Task Restore_OutsideCurrentScope_LeavesDeletedRowUntouched()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var otherScope = Guid.NewGuid();
        Guid id;
        await using (var owner = CreateContext(database, otherScope))
        {
            await owner.Database.EnsureCreatedAsync();
            var item = new Item { Name = "Private", ScopeId = otherScope };
            owner.Add(item);
            await owner.SaveChangesAsync();
            id = item.Id;
            Assert.True((await owner.Repository.SoftDeleteAsync(id)).IsSuccess);
            await owner.SaveChangesAsync();
        }

        await using (var outside = CreateContext(database, Guid.NewGuid()))
        {
            var result = await outside.Repository.RestoreAsync(id);
            Assert.Equal(ErrorMessages.Entity.NotDeleted, result.Error);
            Assert.Empty(outside.ChangeTracker.Entries<Item>());
            Assert.Equal(0, await outside.SaveChangesAsync());
        }

        await using var verify = CreateContext(database, otherScope);
        Assert.Null(await verify.Repository.GetByIdAsync(id));
        Assert.True((await verify.Repository.RestoreAsync(id)).IsSuccess);
        await verify.SaveChangesAsync();
        Assert.NotNull(await verify.Repository.GetByIdAsync(id));
    }

    [PostgresFact]
    public async Task GetAll_WithTiedCreationTimes_PagesNewestFirstWithoutRepeatsOrGaps()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();

        // The newer batch has smaller IDs. Both batches straddle a page boundary.
        var items = Enumerable.Range(1, 15).Select(Item.Numbered).ToArray();
        db.AddRange(items.Skip(8));
        await db.SaveChangesAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        db.AddRange(items.Take(8));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var first = await db.Repository.GetAllAsync(1, 5);
        var second = await db.Repository.GetAllAsync(2, 5);
        var third = await db.Repository.GetAllAsync(3, 5);
        Assert.Equal(["8", "7", "6", "5", "4"], first.Select(x => x.Name));
        Assert.Equal(["3", "2", "1", "15", "14"], second.Select(x => x.Name));
        Assert.Equal(["13", "12", "11", "10", "9"], third.Select(x => x.Name));
        Assert.Empty(await db.Repository.GetAllAsync(4, 5));
        Assert.Empty(db.ChangeTracker.Entries<Item>());
    }

    [PostgresFact]
    public async Task Exists_MatchingPredicate_ReturnsTrue()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        var id = await SeedAsync(db);

        Assert.True(await db.Repository.ExistsAsync(x => x.Id == id && x.Name.StartsWith("Seed")));
    }

    [PostgresFact]
    public async Task Exists_NoMatch_ReturnsFalse()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = CreateContext(database);
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db);

        Assert.False(await db.Repository.ExistsAsync(x => x.Name == "Missing"));
    }

    private RepositoryContext CreateContext(PostgresTestDatabase database, Guid scopeId = default)
    {
        var user = Substitute.For<IUserContext>();
        user.UserId.Returns(_actor);
        return new RepositoryContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(new AuditingInterceptor(user, _clock))
            .Options, scopeId);
    }

    private static async Task<Guid> SeedAsync(RepositoryContext db)
    {
        var item = new Item { Name = "Seed" };
        db.Add(item);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return item.Id;
    }

    // Only the test model has this table. It must never enter a generated application's migration.
    private sealed class RepositoryContext : MyProjectDbContext
    {
        public RepositoryContext(DbContextOptions<MyProjectDbContext> options, Guid scopeId) : base(options)
        {
            ScopeId = scopeId;
            Repository = new BaseEntityRepository<Item>(this, NullLogger<BaseEntityRepository<Item>>.Instance);
        }

        private Guid ScopeId { get; }

        public BaseEntityRepository<Item> Repository { get; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfiguration(new ItemConfiguration());
            modelBuilder.Entity<Item>().HasQueryFilter("Scope", item => item.ScopeId == ScopeId);
        }
    }

    private sealed class Item : BaseEntity
    {
        public Guid ScopeId { get; init; }
        public string Name { get; set; } = string.Empty;

        public static Item Numbered(int number) => new()
        {
            Id = new Guid(number, 0, 0, new byte[8]),
            Name = number.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    private sealed class ItemConfiguration : BaseEntityConfiguration<Item>
    {
        protected override void ConfigureEntity(EntityTypeBuilder<Item> builder) => builder.ToTable("RepositoryItems");
    }
}
