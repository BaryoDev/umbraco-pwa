using BaryoDev.Umbraco.Pwa.Persistence;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Infrastructure.Migrations;

namespace BaryoDev.Umbraco.Pwa.Migrations;

/// <summary>
/// The install table's schema history. Adding a column later means adding a step here and
/// chaining it after the previous state string, never editing an existing step: Umbraco records
/// the last state a site reached, so an edited step never re-runs on sites that already passed it.
/// </summary>
internal class PwaMigrationPlan : MigrationPlan
{
    // `new` because MigrationPlan has its own InitialState meaning the empty starting state.
    // This is the state a site reaches after the first step, which is a different thing.
    public new const string InitialState = "baryodev-pwa-init";

    public const string ShellVersionState = "baryodev-pwa-shell-version";

    public const string InstallFunnelState = "baryodev-pwa-install-funnel";

    public const string OfflineUseState = "baryodev-pwa-offline-use";

    public const string ActiveDaysState = "baryodev-pwa-active-days";

    public const string ContentChangeState = "baryodev-pwa-content-change";

    public const string SyncKeyState = "baryodev-pwa-sync-key";

    public PwaMigrationPlan() : base("BaryoDevPwa")
    {
        From(string.Empty)
            .To<AddPwaInstallTable>(InitialState)
            .To<AddShellVersionColumns>(ShellVersionState)
            .To<AddInstallFunnelColumns>(InstallFunnelState)
            .To<AddOfflineUseColumns>(OfflineUseState)
            .To<AddActiveDayColumns>(ActiveDaysState)
            .To<AddPwaContentChangeTable>(ContentChangeState)
            .To<AddPwaSyncKeyTable>(SyncKeyState);
    }
}

internal class AddPwaSyncKeyTable : AsyncMigrationBase
{
    public AddPwaSyncKeyTable(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        if (TableExists(PwaSyncKeyDto.TableName))
        {
            Logger.LogDebug("{Table} already exists, skipping", PwaSyncKeyDto.TableName);
            return Task.CompletedTask;
        }

        Create.Table<PwaSyncKeyDto>().Do();
        return Task.CompletedTask;
    }
}

internal class AddPwaContentChangeTable : AsyncMigrationBase
{
    public AddPwaContentChangeTable(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        if (TableExists(PwaContentChangeDto.TableName))
        {
            Logger.LogDebug("{Table} already exists, skipping", PwaContentChangeDto.TableName);
            return Task.CompletedTask;
        }

        Create.Table<PwaContentChangeDto>().Do();
        return Task.CompletedTask;
    }
}

internal class AddActiveDayColumns : AsyncMigrationBase
{
    public AddActiveDayColumns(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        // A fresh site gets these from the table step, which is built from the current DTO.
        if (!ColumnExists(PwaInstallDto.TableName, "activeDayBase"))
        {
            Create.Column("activeDayBase").OnTable(PwaInstallDto.TableName).AsDateTime().Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "activeDayMask"))
        {
            Create.Column("activeDayMask").OnTable(PwaInstallDto.TableName).AsInt64().Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "lastLaunchAt"))
        {
            Create.Column("lastLaunchAt").OnTable(PwaInstallDto.TableName).AsDateTime().Nullable().Do();
        }

        return Task.CompletedTask;
    }
}

internal class AddOfflineUseColumns : AsyncMigrationBase
{
    public AddOfflineUseColumns(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        // A fresh site gets these from the table step, which is built from the current DTO.
        if (!ColumnExists(PwaInstallDto.TableName, "offlineMonth"))
        {
            Create.Column("offlineMonth").OnTable(PwaInstallDto.TableName).AsString(7).Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "offlineLaunches"))
        {
            Create.Column("offlineLaunches").OnTable(PwaInstallDto.TableName).AsInt32().Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "cacheServedCount"))
        {
            Create.Column("cacheServedCount").OnTable(PwaInstallDto.TableName).AsInt32().Nullable().Do();
        }

        return Task.CompletedTask;
    }
}

internal class AddShellVersionColumns : AsyncMigrationBase
{
    public AddShellVersionColumns(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        // A fresh site gets these from the table step, which is built from the current DTO.
        if (!ColumnExists(PwaInstallDto.TableName, "shellVersion"))
        {
            Create.Column("shellVersion").OnTable(PwaInstallDto.TableName).AsString(16).Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "shellUpdatedAt"))
        {
            Create.Column("shellUpdatedAt").OnTable(PwaInstallDto.TableName).AsDateTime().Nullable().Do();
        }

        return Task.CompletedTask;
    }
}

internal class AddInstallFunnelColumns : AsyncMigrationBase
{
    public AddInstallFunnelColumns(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        // A fresh site gets these from the table step, which is built from the current DTO.
        if (!ColumnExists(PwaInstallDto.TableName, "promptEligibleAt"))
        {
            Create.Column("promptEligibleAt").OnTable(PwaInstallDto.TableName).AsDateTime().Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "promptShownAt"))
        {
            Create.Column("promptShownAt").OnTable(PwaInstallDto.TableName).AsDateTime().Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "promptOutcome"))
        {
            Create.Column("promptOutcome").OnTable(PwaInstallDto.TableName).AsString(16).Nullable().Do();
        }

        if (!ColumnExists(PwaInstallDto.TableName, "dismissCount"))
        {
            Create.Column("dismissCount").OnTable(PwaInstallDto.TableName).AsInt32().Nullable().Do();
        }

        return Task.CompletedTask;
    }
}

internal class AddPwaInstallTable : AsyncMigrationBase
{
    public AddPwaInstallTable(IMigrationContext context) : base(context)
    {
    }

    protected override Task MigrateAsync()
    {
        if (TableExists(PwaInstallDto.TableName))
        {
            Logger.LogDebug("{Table} already exists, skipping", PwaInstallDto.TableName);
            return Task.CompletedTask;
        }

        Create.Table<PwaInstallDto>().Do();
        return Task.CompletedTask;
    }
}
