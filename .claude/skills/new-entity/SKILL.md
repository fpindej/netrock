---
description: Add a persisted domain type - a new table, BaseEntity subclass, EF Core configuration, DbSet in MyProjectDbContext, or an EF migration. Covers the entity skeleton and the template-versus-derived-project migration rule.
user-invocable: true
---

No `BaseEntity` subclass exists yet: `src/backend/MyProject.Domain/Entities/` holds only `BaseEntity.cs`, and every persisted model today is an Infrastructure model with a plain `IEntityTypeConfiguration`. Start from the skeleton below. For property mapping only, copy `src/backend/MyProject.Infrastructure/Features/Authentication/Configurations/EmailTokenConfiguration.cs` (enum as string, `IsUsed` -> `Used`) and `RefreshTokenConfiguration.cs`. Those are not `BaseEntityConfiguration` subclasses, and `EmailTokenConfiguration` is missing the enum `HasComment`, so do not copy that part.

## Skeleton

```csharp
// src/backend/MyProject.Domain/Entities/Order.cs - must be public (AccessModifierTests.DomainEntities_ShouldBePublic)
namespace MyProject.Domain.Entities;

/// <summary>...</summary>
public class Order : BaseEntity
{
    /// <summary>Required by EF Core.</summary>
    protected Order() { }

    /// <summary>...</summary>
    public Order(string name)
    {
        Id = Guid.NewGuid();   // Id is protected init on BaseEntity
        Name = name;
    }

    /// <summary>...</summary>
    public string Name { get; private set; } = string.Empty;   // string? when optional
    /// <summary>...</summary>
    public bool IsArchived { get; private set; }               // Is*/Has* in C#
    /// <summary>...</summary>
    public OrderStatus Status { get; private set; }            // enum with explicit integer values
    /// <summary>...</summary>
    public ICollection<OrderLine> Lines { get; private set; } = [];
}

// src/backend/MyProject.Infrastructure/Features/Orders/Configurations/OrderConfiguration.cs
namespace MyProject.Infrastructure.Features.Orders.Configurations;   // base class: MyProject.Infrastructure.Persistence.Configurations

/// <summary>...</summary>
internal class OrderConfiguration : BaseEntityConfiguration<Order>
{
    /// <inheritdoc />
    protected override void ConfigureEntity(EntityTypeBuilder<Order> builder)
    {
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.IsArchived).HasColumnName("Archived");   // prefix-free column
        builder.Property(x => x.Status)
            .HasConversion<string>()
            .HasMaxLength(50)
            .HasComment("Values: Draft, Placed, Shipped");
    }
}
```

`BaseEntityConfiguration<T>` already sets the key, audit columns, the `IsDeleted` index and the named `SoftDelete` query filter. Give additional filters their own names so restore can leave them active. `AuditingInterceptor` fills the audit and soft-delete columns. Configurations are picked up by `ApplyConfigurationsFromAssembly`. State changes go through methods on the entity, never public setters.

## Couplings

- Add `DbSet<T>` to `src/backend/MyProject.Infrastructure/Persistence/MyProjectDbContext.cs`.
- Use the default `public` schema. Named schemas are only for the existing groups (`auth`, `audit`, `hangfire`).
- Use `IBaseEntityRepository<T>` (open-generic registration) unless the entity needs a custom repository.
- Client-facing failures get `Error` entries in `src/backend/MyProject.Shared/ErrorMessages.cs`. The code is `{nested_class}_{field_name}` in snake_case; `ErrorMessagesTests` enforces the format and global uniqueness.
- The first real subclass unblocks the skipped `src/backend/tests/MyProject.Component.Tests/Persistence/BaseEntityRepositoryTests.cs` (issue #174).

## Migration

- **Template** (`init.sh` at the repo root, no `Persistence/Migrations` folder): no migrations are committed. `init.sh` wipes the folder and creates the `Initial` migration for a derived project. Add no migration. List the schema change under Heads-up in the PR body so derived projects add the migration (/create-pr, `.claude/skills/create-pr/SKILL.md`).
- **Derived project** (`Persistence/Migrations` exists): run `dotnet tool restore` (dotnet-ef is a local tool in `.config/dotnet-tools.json`), then:
  ```bash
  dotnet ef migrations add {Name} --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
  ```
  In development, the API applies migrations at startup (`InitializeDatabaseAsync`).

Service, controller and API surface: /new-endpoint (`.claude/skills/new-endpoint/SKILL.md`).
