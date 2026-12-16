using Pulumi;
using Pulumi.Aws.Rds;
using Pulumi.Aws.Rds.Inputs;
using System.Collections.Immutable;
using Whispa.Aws.Pulumi.Configuration;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Creates RDS PostgreSQL database:
/// - DB subnet group (private subnets)
/// - RDS PostgreSQL 17 instance
/// - Parameter group for PostgreSQL tuning and pgaudit audit logging
///
/// The database is placed in private subnets and only accessible from ECS tasks.
/// </summary>
public class DatabaseStack : ComponentResource
{
    /// <summary>RDS instance identifier used for CloudWatch alarms and operational tooling</summary>
    public Output<string> DbInstanceIdentifier { get; }

    /// <summary>Database endpoint hostname</summary>
    public Output<string> DbEndpoint { get; }

    /// <summary>Database port</summary>
    public Output<int> DbPort { get; }

    /// <summary>Full database connection string for asyncpg</summary>
    public Output<string> DatabaseUrl { get; }

    /// <summary>RDS log streams exported to CloudWatch Logs (captures pgaudit output).</summary>
    public static readonly string[] CloudwatchLogsExports = { "postgresql", "upgrade" };

    /// <summary>
    /// Required PostgreSQL parameter settings, including TLS enforcement and pgaudit.
    /// </summary>
    public static (string Name, string Value, string? ApplyMethod)[] RequiredPostgresParameters() =>
    [
        // Enforce SSL/TLS on every client connection to RDS
        ("rds.force_ssl", "1", "pending-reboot"),
        // Log slow queries (for debugging)
        ("log_min_duration_statement", "1000", null),
        // Connection pooling friendly settings
        ("idle_in_transaction_session_timeout", "60000", null),
        // Audit logging: pgaudit records schema and role/permission changes in the
        // PostgreSQL log. Loading the library is static, so it takes effect after the
        // next reboot of the instance.
        ("shared_preload_libraries", "pg_stat_statements,pgaudit", "pending-reboot"),
        ("pgaudit.log", "ddl,role", null),
    ];

    public DatabaseStack(
        string name,
        WhispaConfig config,
        Output<ImmutableArray<string>> privateSubnetIds,
        Output<string> securityGroupId,
        Output<string> dbPassword,
        ComponentResourceOptions? options = null)
        : base("whispa:database:DatabaseStack", name, options)
    {
        // Create DB subnet group using private subnets
        var subnetGroup = new SubnetGroup($"{name}-subnet-group", new SubnetGroupArgs
        {
            SubnetIds = privateSubnetIds,
            Description = "Subnet group for Whispa RDS",
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("db-subnet-group"),
            },
        }, new CustomResourceOptions { Parent = this });

        // Create parameter group for PostgreSQL 17
        var parameterGroup = new ParameterGroup($"{name}-params", new ParameterGroupArgs
        {
            Family = "postgres17",
            Description = "Parameter group for Whispa PostgreSQL",
            Parameters = RequiredPostgresParameters()
                .Select(p =>
                {
                    var arg = new ParameterGroupParameterArgs
                    {
                        Name = p.Name,
                        Value = p.Value,
                    };
                    if (p.ApplyMethod is not null)
                    {
                        arg.ApplyMethod = p.ApplyMethod;
                    }
                    return arg;
                })
                .ToArray(),
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("db-params"),
            },
        }, new CustomResourceOptions { Parent = this });

        // Create RDS PostgreSQL instance
        var dbInstance = new Instance($"{name}-postgres", new InstanceArgs
        {
            // Engine configuration
            Engine = "postgres",
            EngineVersion = "17",
            InstanceClass = config.DbInstanceClass,

            // Storage
            AllocatedStorage = config.DbAllocatedStorage,
            StorageType = "gp3",
            StorageEncrypted = true,

            // Database configuration
            DbName = config.DbName,
            Username = config.DbUsername,
            Password = dbPassword,
            ParameterGroupName = parameterGroup.Name,

            // Network configuration
            DbSubnetGroupName = subnetGroup.Name,
            VpcSecurityGroupIds = new[] { securityGroupId },
            PubliclyAccessible = false,

            // Availability & backup
            MultiAz = config.DbMultiAz,
            BackupRetentionPeriod = config.DbBackupRetentionDays,
            BackupWindow = "03:00-04:00",  // 3-4 AM UTC
            MaintenanceWindow = "Mon:04:00-Mon:05:00",  // Monday 4-5 AM UTC

            // Performance Insights (free tier for 7 days retention)
            PerformanceInsightsEnabled = true,
            PerformanceInsightsRetentionPeriod = 7,

            // Export PostgreSQL and upgrade logs (including pgaudit) to CloudWatch Logs
            EnabledCloudwatchLogsExports = CloudwatchLogsExports,

            // Deletion protection - defaults to IsProduction, overridable via deletionProtection
            DeletionProtection = config.DeletionProtection,

            // Skip final snapshot for easier cleanup in dev
            // For prod: final snapshot identifier is static to avoid Pulumi drift on each run
            SkipFinalSnapshot = !config.IsProduction,
            FinalSnapshotIdentifier = config.IsProduction
                ? config.ResourceName("final-snapshot")
                : null,

            // Auto minor version upgrades
            AutoMinorVersionUpgrade = true,

            // Copy tags to snapshots
            CopyTagsToSnapshot = true,

            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("postgres"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        DbInstanceIdentifier = dbInstance.Identifier;
        DbEndpoint = dbInstance.Endpoint.Apply(e => e.Split(':')[0]);  // Remove port from endpoint
        DbPort = Output.Create(5432);

        // Construct asyncpg connection string
        // Format: postgresql+asyncpg://user:password@host:port/database
        DatabaseUrl = Output.All(dbPassword, dbInstance.Endpoint).Apply(values =>
        {
            var password = values[0];
            var endpoint = values[1].Split(':')[0];  // Remove port from endpoint
            return $"postgresql+asyncpg://whispa_admin:{password}@{endpoint}:5432/{config.DbName}";
        });

        RegisterOutputs();
    }
}
