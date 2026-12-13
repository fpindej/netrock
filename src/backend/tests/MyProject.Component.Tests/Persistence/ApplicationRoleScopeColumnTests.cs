using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Pins the PostgreSQL shape of the <c>auth.Roles.Scope</c> column. The template ships no
/// migrations, but a project that already ran init generates one that adds this column to a
/// populated roles table, so the column default decides what every existing row gets before the
/// seeder converges the built-in roles. The InMemory provider cannot show any of this, so these
/// tests build the Npgsql model without connecting.
/// </summary>
public class ApplicationRoleScopeColumnTests
{
    private const string ConnectionString = "Host=localhost;Database=model_only;Username=test;Password=test";

    [Fact]
    public void UpgradeMigration_AddsRequiredColumnDefaultingExistingRowsToTenant()
    {
        using var context = CreateContext<MyProjectDbContext>();
        using var previous = CreateContext<PreScopeDbContext>();
        var model = context.GetService<IDesignTimeModel>().Model;
        var previousModel = previous.GetService<IDesignTimeModel>().Model;

        var operations = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(previousModel.GetRelationalModel(), model.GetRelationalModel());
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(operations, model);

        // 'Tenant', the one value valid for every role: startup refuses to run while a role stores
        // anything but exactly 'Tenant' or 'Platform' (an empty string included, although EF reads
        // it as Tenant), and Tenant fails closed for the grants-all Superuser row until the seeder
        // converges it.
        Assert.Contains(commands, c => c.CommandText.Contains(
            """ALTER TABLE auth."Roles" ADD "Scope" character varying(20) NOT NULL DEFAULT 'Tenant';""",
            StringComparison.Ordinal));
    }

    [Fact]
    public void RolesTable_HasNoCheckConstraint()
    {
        // No check constraint ties GrantsAllPermissions to Platform: on an initialised database the
        // migration adding it would fail on the existing Superuser row, which defaults to Tenant
        // until the seeder converges it. The startup checks enforce the rule instead.
        using var context = CreateContext<MyProjectDbContext>();

        var table = context.GetService<IDesignTimeModel>().Model.GetRelationalModel().FindTable("Roles", "auth");

        Assert.NotNull(table);
        Assert.Empty(table.CheckConstraints);
    }

    [Fact]
    public void ScopeColumn_DocumentsItsValues()
    {
        using var context = CreateContext<MyProjectDbContext>();

        var column = context.GetService<IDesignTimeModel>().Model.GetRelationalModel()
            .FindTable("Roles", "auth")?.FindColumn(nameof(ApplicationRole.Scope));

        Assert.NotNull(column);
        Assert.False(column.IsNullable);
        Assert.Equal("Tenant", column.DefaultValue);
        Assert.Contains("'Tenant'", column.Comment);
        Assert.Contains("'Platform'", column.Comment);
    }

    [Fact]
    public void UnknownScopeCheck_ComparesTheStoredTextWithoutReadingIt()
    {
        // EF throws converting an unknown stored name back to RoleScope, so the startup check for
        // such rows must compare the text in SQL and select only the role name
        using var context = CreateContext<MyProjectDbContext>();

        var sql = ApplicationBuilderExtensions.RolesWithUnknownScope(context).ToQueryString();

        // Normalize both sides: on a CRLF checkout the raw literal itself contains \r\n
        const string expected = """
            SELECT r."Name"
            FROM auth."Roles" AS r
            WHERE r."Scope" NOT IN ('Tenant', 'Platform')
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), sql.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Model_RaisesNoDatabaseDefaultSentinelWarning()
    {
        // EF warns when a database default differs from the CLR default (its sentinel): inserts of
        // the CLR default would then silently receive the database default instead. Tenant is
        // both, so building the model must not raise the warning.
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(ConnectionString)
            .ConfigureWarnings(w => w.Throw(RelationalEventId.BoolWithDefaultWarning))
            .Options;
        using var context = new MyProjectDbContext(options);

        var exception = Record.Exception(() => context.GetService<IDesignTimeModel>().Model);

        Assert.Null(exception);
    }

    private static TContext CreateContext<TContext>() where TContext : MyProjectDbContext
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return (TContext)Activator.CreateInstance(typeof(TContext), options)!;
    }

    /// <summary>
    /// The model as it was before the <c>Scope</c> column existed: the source of the upgrade diff.
    /// </summary>
    private sealed class PreScopeDbContext(DbContextOptions<MyProjectDbContext> options) : MyProjectDbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<ApplicationRole>().Ignore(r => r.Scope);
        }
    }
}
