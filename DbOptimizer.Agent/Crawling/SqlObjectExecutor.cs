using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DbOptimizer.Agent.Configuration;
using DbOptimizer.Contracts.Dtos;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace DbOptimizer.Agent.Crawling;

/// <summary>
/// Performance metrics captured from a single execution of a SQL object.
/// ColumnSchema is null when the execution produced no data result set (e.g. void procs).
/// ResultHash is null when there was no data result set to hash or when the row threshold was exceeded.
/// </summary>
public record CapturedMetrics(
    long ExecutionMs,
    long LogicalReads,
    long CpuTimeMs,
    int RowsReturned,
    string? ExecutionPlanXml,
    IReadOnlyList<string> MissingIndexSuggestions,
    IReadOnlyList<(string Name, string TypeName)>? ColumnSchema,
    ulong? ResultHash,
    /// <summary>Hash of sorted per-row hashes — order-independent. Null when threshold exceeded.</summary>
    ulong? OrderIndependentHash,
    bool ChecksumExcludedImpreciseColumns,
    /// <summary>True when the row count exceeded the threshold and ResultHash is null.</summary>
    bool ChecksumThresholdExceeded,
    /// <summary>True when row count exceeded OrderIndependentHashRowLimit.</summary>
    bool RowHashCapExceeded,
    /// <summary>
    /// Up to 500 rows of double? values for each excluded float/real/money column.
    /// Null when no imprecise columns were present.
    /// </summary>
    IReadOnlyList<double?[]>? FloatColumnSample);

/// <summary>
/// Executes stored procedures, views, and functions against the customer's SQL Server
/// and captures execution plan and performance statistics.
/// </summary>
public class SqlObjectExecutor
{
    private readonly string _connectionString;
    private readonly AgentConfiguration _configuration;
    private readonly ILogger<SqlObjectExecutor> _logger;

    // ObjectTypeId constants — must match ObjectTypeMap in SqlServerCrawler.
    private const int StoredProcedure  = 1;
    private const int View             = 2;
    private const int ScalarFunction   = 3;
    private const int InlineTVF        = 4;
    private const int MultiStatementTVF = 5;

    // "Table 'X'. Scan count N, logical reads 5, ..."
    private static readonly Regex LogicalReadsRegex = new(
        @"logical reads (\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "SQL Server Execution Times:\r\n   CPU time = 16 ms,  elapsed time = 42 ms."
    private static readonly Regex CpuTimeRegex = new(
        @"CPU time = (\d+) ms",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Matches the CREATE/ALTER header through the schema-qualified object name.
    // Groups: (1) = CREATE [OR ALTER] / ALTER, (2) = keyword, full schema.name match consumed.
    // Multiline + ^\s* ensures only a CREATE/ALTER that starts its own line is matched,
    // which prevents false matches inside SQL single-line comments such as
    // "-- Complete CREATE OR ALTER FUNCTION [optimizer].[Name]" that Claude sometimes
    // emits at the top of its <optimized_sql> block.
    private static readonly Regex ObjectHeaderRegex = new(
        @"^\s*(CREATE\s+(?:OR\s+ALTER\s+)?|ALTER\s+)(PROCEDURE|PROC|VIEW|FUNCTION)\s+(?:\[?\w+\]?\s*\.\s*)?\[?\w+\]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Multiline);

    public string ConnectionString => _connectionString;

    public SqlObjectExecutor(AgentConfiguration configuration, ILogger<SqlObjectExecutor> logger)
    {
        _connectionString = configuration.SqlConnectionString;
        _configuration    = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Executes the object with the supplied parameters under STATISTICS IO/TIME/XML ON
    /// and returns captured performance metrics including the actual execution plan.
    /// </summary>
    public async Task<CapturedMetrics> ExecuteAndCaptureAsync(
        JobObjectDto jobObject,
        string parametersJson,
        CancellationToken cancellationToken = default)
    {
        await using var resolveConn = new SqlConnection(_connectionString);
        await resolveConn.OpenAsync(cancellationToken);
        var resolved = await ResolveParametersAsync(parametersJson, resolveConn, cancellationToken);
        return await ExecuteAndCaptureAsync(jobObject, resolved, cancellationToken);
    }

    /// <summary>
    /// Overload accepting pre-resolved parameters. Use when the same resolved values
    /// must be reused across original and optimized executions for a fair comparison.
    /// </summary>
    public async Task<CapturedMetrics> ExecuteAndCaptureAsync(
        JobObjectDto jobObject,
        Dictionary<string, object?> resolvedParameters,
        CancellationToken cancellationToken = default)
    {
        var infoMessages = new List<string>();

        await using var connection = new SqlConnection(_connectionString);
        connection.InfoMessage += (_, e) => infoMessages.Add(e.Message);
        await connection.OpenAsync(cancellationToken);

        var parameters = resolvedParameters;

        const string statsSql = """
            SET STATISTICS IO ON;
            SET STATISTICS TIME ON;
            SET STATISTICS XML ON;
            """;

        await using (var statsCmd = new SqlCommand(statsSql, connection))
        {
            await statsCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        using var execCmd = BuildExecuteCommand(jobObject, parameters, connection);
        execCmd.CommandTimeout = 120;

        string? planXml = null;
        int rowsReturned = 0;
        IReadOnlyList<(string Name, string TypeName)>? columnSchema = null;
        ulong? resultHash = null;
        ulong? orderIndependentHash = null;
        bool checksumExcludedImprecise = false;
        bool rowHashCapExceeded = false;
        bool checksumThresholdExceeded = false;
        IReadOnlyList<double?[]>? floatColumnSample = null;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var reader = await execCmd.ExecuteReaderAsync(cancellationToken);

        do
        {
            // The XML plan result set has a single column whose name contains "XML Showplan".
            if (reader.FieldCount == 1 &&
                reader.GetName(0).Contains("XML Showplan", StringComparison.OrdinalIgnoreCase))
            {
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
                    planXml = reader.GetString(0);

                continue;
            }

            // First data result set: capture schema and compute a streaming checksum.
            if (columnSchema is null && reader.FieldCount > 0)
            {
                var cols = new List<(string Name, string TypeName)>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                    cols.Add((reader.GetName(i), reader.GetDataTypeName(i)));
                columnSchema = cols;

                var hashResult = await ResultSetHasher.HashCurrentResultSetAsync(
                    reader, columnSchema, _configuration.ChecksumRowThreshold,
                    _logger, jobObject.ObjectName, cancellationToken,
                    _configuration.OrderIndependentHashRowLimit);
                resultHash = hashResult.Hash;
                orderIndependentHash = hashResult.OrderIndependentHash;
                checksumExcludedImprecise = hashResult.ExcludedImpreciseColumns;
                checksumThresholdExceeded = hashResult.ThresholdExceeded;
                rowHashCapExceeded = hashResult.RowHashCapExceeded;
                floatColumnSample = hashResult.FloatSample;
                rowsReturned += hashResult.RowCount;
            }
            else
            {
                // Subsequent result sets: count rows only (schema and hash cover the first set).
                while (await reader.ReadAsync(cancellationToken))
                    rowsReturned++;
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        sw.Stop();

        long logicalReads = SumRegexCaptures(LogicalReadsRegex, infoMessages);
        long cpuTimeMs    = SumRegexCaptures(CpuTimeRegex, infoMessages);
        var  missingIndexes = ParseMissingIndexes(planXml);

        _logger.LogDebug(
            "Executed [{Schema}].[{Object}]: {ElapsedMs}ms elapsed, {CpuMs}ms CPU, " +
            "{LogicalReads} logical reads, {Rows} rows returned",
            jobObject.SchemaName, jobObject.ObjectName,
            sw.ElapsedMilliseconds, cpuTimeMs, logicalReads, rowsReturned);

        return new CapturedMetrics(
            ExecutionMs:                       sw.ElapsedMilliseconds,
            LogicalReads:                      logicalReads,
            CpuTimeMs:                         cpuTimeMs,
            RowsReturned:                      rowsReturned,
            ExecutionPlanXml:                  planXml,
            MissingIndexSuggestions:           missingIndexes,
            ColumnSchema:                      columnSchema,
            ResultHash:                        resultHash,
            OrderIndependentHash:              orderIndependentHash,
            ChecksumExcludedImpreciseColumns:  checksumExcludedImprecise,
            ChecksumThresholdExceeded:         checksumThresholdExceeded,
            RowHashCapExceeded:                rowHashCapExceeded,
            FloatColumnSample:                 floatColumnSample);
    }

    /// <summary>
    /// Returns the estimated execution plan XML for the object without executing it.
    /// Uses SET SHOWPLAN_XML ON so SQL Server compiles and returns the plan without
    /// touching any data. Parameters are discovered from sys.parameters and passed as
    /// NULL so SQL Server can bind and compile the plan for objects with required parameters.
    /// Returns null if the object does not produce a showplan result set.
    /// </summary>
    public async Task<string?> GetEstimatedPlanAsync(
        JobObjectDto jobObject,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // Query sys.parameters BEFORE enabling SHOWPLAN_XML — once SHOWPLAN_XML is ON, every
        // statement returns a plan result set instead of executing, so catalog queries return
        // no rows and the parameter dictionary would be empty.
        var nullParameters = await GetNullParametersAsync(jobObject, connection, cancellationToken);

        await using (var onCmd = new SqlCommand("SET SHOWPLAN_XML ON;", connection))
        {
            await onCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // SHOWPLAN_XML compiles without executing, but SQL Server still validates that all
        // required parameters are supplied. Pass NULL for each parameter so the plan can be
        // compiled regardless of actual values.
        using var execCmd = BuildExecuteCommand(jobObject, nullParameters, connection);
        execCmd.CommandTimeout = 30;

        string? planXml = null;

        await using var reader = await execCmd.ExecuteReaderAsync(cancellationToken);

        do
        {
            // SHOWPLAN_XML returns a single-column result set whose column name contains
            // "XML Showplan" — the same convention as STATISTICS XML.
            if (reader.FieldCount == 1 &&
                reader.GetName(0).Contains("XML Showplan", StringComparison.OrdinalIgnoreCase))
            {
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
                    planXml = reader.GetString(0);

                continue;
            }

            // Drain any other result sets (shouldn't appear with SHOWPLAN_XML, but be safe).
            while (await reader.ReadAsync(cancellationToken)) { }
        }
        while (await reader.NextResultAsync(cancellationToken));

        // Connection is disposed here, which automatically resets SHOWPLAN_XML for the session.
        return planXml;
    }

    /// <summary>
    /// Creates the staging schema if absent, rewrites the object header to target
    /// [stagingSchema].[objectName], then executes as CREATE OR ALTER.
    /// </summary>
    public async Task DeployUnderOptimizerSchemaAsync(
        JobObjectDto jobObject,
        string optimizedDefinition,
        string stagingSchema,
        CancellationToken cancellationToken = default)
    {
        var escapedSchema = EscapeIdentifier(stagingSchema);
        var ensureSchemaSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = {EscapeStringLiteral(stagingSchema)})
                EXEC('CREATE SCHEMA {escapedSchema}');
            """;

        var rewrittenDefinition = RewriteObjectHeader(jobObject, optimizedDefinition, stagingSchema);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var schemaCmd = new SqlCommand(ensureSchemaSql, connection))
        {
            await schemaCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var deployCmd = new SqlCommand(rewrittenDefinition, connection)
        {
            CommandTimeout = 60
        };
        await deployCmd.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogInformation(
            "Deployed [{StagingSchema}].[{ObjectName}] (TypeId={ObjectTypeId})",
            stagingSchema, jobObject.ObjectName, jobObject.ObjectTypeId);
    }

    /// <summary>
    /// Drops the object from the staging schema via DROP [TYPE] IF EXISTS.
    /// </summary>
    public async Task RemoveFromOptimizerSchemaAsync(
        JobObjectDto jobObject,
        string stagingSchema,
        CancellationToken cancellationToken = default)
    {
        var dropSql = BuildDropSql(jobObject, stagingSchema);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var dropCmd = new SqlCommand(dropSql, connection)
        {
            CommandTimeout = 30
        };
        await dropCmd.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogInformation(
            "Dropped [{StagingSchema}].[{ObjectName}] from staging schema",
            stagingSchema, jobObject.ObjectName);
    }

    /// <summary>
    /// Returns true if [stagingSchema].[objectName] already exists in the customer database.
    /// Used as a pre-deployment guard to detect collisions at benchmark time.
    /// </summary>
    public async Task<bool> StagingObjectExistsAsync(
        string stagingSchema,
        string objectName,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT COUNT(1)
            FROM sys.objects o
            INNER JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name = @schema AND o.name = @name
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@schema", stagingSchema);
        cmd.Parameters.AddWithValue("@name", objectName);

        var count = (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        return count > 0;
    }

    /// <summary>
    /// Drops the entire staging schema as a catch-all cleanup after all objects for a job
    /// have been benchmarked. Only succeeds when the schema is empty (per-object cleanup
    /// should have removed all objects already).
    /// </summary>
    public async Task DropStagingSchemaAsync(
        string stagingSchema,
        CancellationToken cancellationToken = default)
    {
        var escapedSchema = EscapeIdentifier(stagingSchema);
        var dropSchemaSql = $"DROP SCHEMA IF EXISTS {escapedSchema}";

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var cmd = new SqlCommand(dropSchemaSql, connection) { CommandTimeout = 30 };
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        _logger.LogInformation("Dropped staging schema [{StagingSchema}]", stagingSchema);
    }

    // -------------------------------------------------------------------------
    // Determinism probe
    // -------------------------------------------------------------------------

    /// <summary>
    /// Executes the original object twice with identical resolved parameter values and compares
    /// the XxHash64 of each result set.  Returns true if both hashes match (deterministic),
    /// false if they differ.
    /// <para>
    /// Parameters with <c>$query</c> envelopes are resolved once and reused for both runs so
    /// a randomised sampling query (e.g. <c>ORDER BY NEWID()</c>) does not create a false
    /// non-determinism signal.  Each run uses its own connection to avoid temp-table conflicts
    /// between sequential executions.
    /// </para>
    /// </summary>
    public async Task<bool> ProbeIsDeterministicAsync(
        JobObjectDto jobObject,
        string parametersJson,
        CancellationToken cancellationToken = default)
    {
        // Resolve $query parameters once on a short-lived connection so both probe runs
        // receive the exact same argument values.
        Dictionary<string, object?> parameters;
        await using (var resolveConn = new SqlConnection(_connectionString))
        {
            await resolveConn.OpenAsync(cancellationToken);
            parameters = await ResolveParametersAsync(parametersJson, resolveConn, cancellationToken);
        }

        var hash1 = await ExecuteAndComputeHashAsync(jobObject, parameters, cancellationToken);
        var hash2 = await ExecuteAndComputeHashAsync(jobObject, parameters, cancellationToken);

        var isDeterministic = hash1 == hash2;

        _logger.LogDebug(
            "Determinism probe [{Schema}].[{Object}]: run1={H1:X16}, run2={H2:X16}, deterministic={Det}",
            jobObject.SchemaName, jobObject.ObjectName, hash1 ?? 0, hash2 ?? 0, isDeterministic);

        return isDeterministic;
    }

    /// <summary>
    /// Re-executes the object and computes an XxHash64 over a 3-band statistical sample.
    /// Used after <see cref="ExecuteAndCaptureAsync"/> reports <c>ChecksumThresholdExceeded</c>
    /// so that large result sets still get a meaningful (sampled) checksum.
    /// </summary>
    /// <param name="totalRows">
    /// Expected row count from the earlier execution — used to position the middle and last bands.
    /// </param>
    public async Task<ulong?> ComputeSampledChecksumAsync(
        JobObjectDto jobObject,
        string parametersJson,
        int totalRows,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var parameters = await ResolveParametersAsync(parametersJson, connection, cancellationToken);

        using var cmd = BuildExecuteCommand(jobObject, parameters, connection);
        cmd.CommandTimeout = 120;

        ulong? hash = null;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        do
        {
            if (reader.FieldCount == 0)
            {
                while (await reader.ReadAsync(cancellationToken)) { }
                continue;
            }

            if (hash is null)
            {
                var schema = new List<(string Name, string TypeName)>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                    schema.Add((reader.GetName(i), reader.GetDataTypeName(i)));

                hash = await ResultSetHasher.ComputeSampledHashAsync(
                    reader, schema, totalRows, _logger, jobObject.ObjectName, cancellationToken);
            }
            else
            {
                while (await reader.ReadAsync(cancellationToken)) { }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return hash;
    }

    /// <summary>
    /// Lightweight execution that produces only a result-set hash — no statistics, no plan XML.
    /// Used exclusively for the determinism probe so those runs never pollute ExecutionResults.
    /// Returns null when the object produces no data result set.
    /// </summary>
    private async Task<ulong?> ExecuteAndComputeHashAsync(
        JobObjectDto jobObject,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        using var cmd = BuildExecuteCommand(jobObject, parameters, connection);
        cmd.CommandTimeout = 120;

        ulong? hash = null;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        do
        {
            // No SET STATISTICS XML ON here, so there are no XML Showplan result sets.
            // Skip empty result sets (FieldCount == 0) that some procs emit for DML rows-affected.
            if (reader.FieldCount == 0)
            {
                while (await reader.ReadAsync(cancellationToken)) { }
                continue;
            }

            // Hash the first data result set; drain any additional ones.
            if (hash is null)
            {
                var schema = new List<(string Name, string TypeName)>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                    schema.Add((reader.GetName(i), reader.GetDataTypeName(i)));

                var hashResult = await ResultSetHasher.HashCurrentResultSetAsync(
                    reader, schema, _configuration.ChecksumRowThreshold,
                    _logger, jobObject.ObjectName, cancellationToken);
                hash = hashResult.Hash;
            }
            else
            {
                while (await reader.ReadAsync(cancellationToken)) { }
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return hash;
    }

    // -------------------------------------------------------------------------
    // Command building
    // -------------------------------------------------------------------------

    /// <summary>
    /// Queries sys.parameters for the object and returns a dictionary of parameter name → null.
    /// Views have no parameters and return an empty dictionary.
    /// </summary>
    private static async Task<Dictionary<string, object?>> GetNullParametersAsync(
        JobObjectDto jobObject,
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (jobObject.ObjectTypeId == View)
            return [];

        const string sql = """
            SELECT p.name
            FROM sys.parameters p
            INNER JOIN sys.objects o ON p.object_id = o.object_id
            INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
            WHERE s.name = @schema
              AND o.name = @name
              AND p.parameter_id > 0
            ORDER BY p.parameter_id;
            """;

        var result = new Dictionary<string, object?>();

        await using var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("@schema", jobObject.SchemaName);
        cmd.Parameters.AddWithValue("@name",   jobObject.ObjectName);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result[reader.GetString(0)] = null;

        return result;
    }

    private static SqlCommand BuildExecuteCommand(
        JobObjectDto jobObject,
        Dictionary<string, object?> parameters,
        SqlConnection connection)
    {
        var schema = EscapeIdentifier(jobObject.SchemaName);
        var name   = EscapeIdentifier(jobObject.ObjectName);
        var fullName = $"{schema}.{name}";

        return jobObject.ObjectTypeId switch
        {
            StoredProcedure                     => BuildSpCommand(fullName, parameters, connection),
            View                                => new SqlCommand($"SELECT * FROM {fullName}", connection),
            ScalarFunction                      => BuildFunctionCommand(fullName, parameters, connection, scalar: true),
            InlineTVF or MultiStatementTVF      => BuildFunctionCommand(fullName, parameters, connection, scalar: false),
            _ => throw new InvalidOperationException($"Unsupported ObjectTypeId: {jobObject.ObjectTypeId}")
        };
    }

    private static SqlCommand BuildSpCommand(
        string fullName,
        Dictionary<string, object?> parameters,
        SqlConnection connection)
    {
        var cmd = new SqlCommand(fullName, connection)
        {
            CommandType = System.Data.CommandType.StoredProcedure
        };

        foreach (var (name, value) in parameters)
        {
            var paramName = name.StartsWith('@') ? name : $"@{name}";
            cmd.Parameters.AddWithValue(paramName, value ?? DBNull.Value);
        }

        return cmd;
    }

    private static SqlCommand BuildFunctionCommand(
        string fullName,
        Dictionary<string, object?> parameters,
        SqlConnection connection,
        bool scalar)
    {
        var cmd = new SqlCommand(string.Empty, connection);
        var placeholders = new List<string>(parameters.Count);
        int i = 0;

        foreach (var (_, value) in parameters)
        {
            var p = $"@p{i++}";
            placeholders.Add(p);
            cmd.Parameters.AddWithValue(p, value ?? DBNull.Value);
        }

        var args = string.Join(", ", placeholders);
        // For scalar functions, a plain "SELECT [schema].[fn](args)" triggers SQL Server
        // error 4121 for any non-dbo schema: the parser ambiguously reads [schema] as a
        // column reference rather than a UDF qualifier.  Adding a single-row dummy FROM
        // clause via VALUES gives SQL Server a proper row context, which forces it to
        // resolve [schema].[fn] as a function call.  This works for dbo and all user
        // schemas (including [optimizer]).
        cmd.CommandText = scalar
            ? $"SELECT {fullName}({args}) FROM (VALUES(1)) AS _(_)"
            : $"SELECT * FROM {fullName}({args})";

        return cmd;
    }

    // -------------------------------------------------------------------------
    // Rewrite / drop helpers
    // -------------------------------------------------------------------------

    private static string RewriteObjectHeader(JobObjectDto jobObject, string definition, string stagingSchema)
    {
        var keyword      = GetObjectKeyword(jobObject.ObjectTypeId);
        var objectName   = EscapeIdentifier(jobObject.ObjectName);
        var schemaName   = EscapeIdentifier(stagingSchema);

        if (!ObjectHeaderRegex.IsMatch(definition))
            throw new InvalidOperationException(
                $"Could not locate a CREATE/ALTER {keyword} header in the definition of {objectName}. " +
                $"Unable to rewrite the header for deployment to the {schemaName} schema.");

        // Replace the first CREATE/ALTER ... PROCEDURE/FUNCTION/VIEW [schema].[name]
        // with CREATE OR ALTER KEYWORD [stagingSchema].[name].
        return ObjectHeaderRegex.Replace(
            definition,
            _ => $"CREATE OR ALTER {keyword} {schemaName}.{objectName}",
            count: 1);
    }

    private static string BuildDropSql(JobObjectDto jobObject, string stagingSchema)
    {
        var objectName = EscapeIdentifier(jobObject.ObjectName);
        var schemaName = EscapeIdentifier(stagingSchema);
        var dropType   = GetObjectKeyword(jobObject.ObjectTypeId);
        return $"DROP {dropType} IF EXISTS {schemaName}.{objectName}";
    }

    /// <summary>Escapes a value for use as a T-SQL string literal (single-quote escaping).</summary>
    private static string EscapeStringLiteral(string value) => $"N'{value.Replace("'", "''")}'";


    private static string GetObjectKeyword(int objectTypeId) => objectTypeId switch
    {
        StoredProcedure                          => "PROCEDURE",
        View                                     => "VIEW",
        ScalarFunction or InlineTVF or MultiStatementTVF => "FUNCTION",
        _ => throw new InvalidOperationException($"Unsupported ObjectTypeId: {objectTypeId}")
    };

    private static string EscapeIdentifier(string name)
    {
        name = name.Trim('[', ']');
        return $"[{name.Replace("]", "]]")}]";
    }

    // -------------------------------------------------------------------------
    // Parsing
    // -------------------------------------------------------------------------

    /// <summary>
    /// <summary>
    /// Parses parametersJson and resolves any $query-envelope values by executing their
    /// sampling query against the live database. Literal values are returned unchanged.
    /// On query failure, substitutes DBNull and logs a warning so execution can continue.
    /// Public so callers can resolve once and pass to multiple ExecuteAndCaptureAsync calls.
    /// </summary>
    public async Task<Dictionary<string, object?>> ResolveParametersAsync(
        string parametersJson,
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(parametersJson))
            return result;

        using var doc = JsonDocument.Parse(parametersJson);

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("$query", out var queryElement))
            {
                var queryText = queryElement.GetString();
                if (!string.IsNullOrWhiteSpace(queryText))
                {
                    result[prop.Name] = await ExecuteScalarSamplingQueryAsync(queryText, connection, cancellationToken);
                    continue;
                }
            }

            result[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? (object?)l : prop.Value.GetDouble(),
                JsonValueKind.True   => true,
                JsonValueKind.False  => false,
                JsonValueKind.Null   => null,
                _                   => prop.Value.GetRawText()
            };
        }

        return result;
    }

    private async Task<object?> ExecuteScalarSamplingQueryAsync(
        string queryText,
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = new SqlCommand(queryText, connection) { CommandTimeout = 30 };
            var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
            return scalar == DBNull.Value ? null : scalar;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to resolve AI-generated $query sampling query — substituting NULL. Query: {Query}",
                queryText);
            return DBNull.Value;
        }
    }

    private static Dictionary<string, object?> ParseParameters(string parametersJson)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(parametersJson))
            return result;

        using var doc = JsonDocument.Parse(parametersJson);

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            result[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? (object?)l : prop.Value.GetDouble(),
                JsonValueKind.True   => true,
                JsonValueKind.False  => false,
                JsonValueKind.Null   => null,
                _                   => prop.Value.GetRawText()
            };
        }

        return result;
    }

    private static long SumRegexCaptures(Regex regex, List<string> messages)
    {
        long total = 0;

        foreach (var msg in messages)
        {
            foreach (Match m in regex.Matches(msg))
            {
                if (long.TryParse(m.Groups[1].Value, out var n))
                    total += n;
            }
        }

        return total;
    }

    private static IReadOnlyList<string> ParseMissingIndexes(string? planXml)
    {
        if (string.IsNullOrWhiteSpace(planXml))
            return [];

        var suggestions = new List<string>();

        try
        {
            var doc = XDocument.Parse(planXml);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

            foreach (var group in doc.Descendants(ns + "MissingIndexGroup"))
            {
                var impact = group.Attribute("Impact")?.Value ?? "?";

                foreach (var index in group.Elements(ns + "MissingIndex"))
                {
                    var table  = index.Attribute("Table")?.Value  ?? "";
                    var schema = index.Attribute("Schema")?.Value ?? "";

                    var equalityCols = ColNames(index, ns, "EQUALITY");
                    var inequalityCols = ColNames(index, ns, "INEQUALITY");
                    var includeCols  = ColNames(index, ns, "INCLUDE");

                    var keyCols = new List<string>();
                    if (equalityCols.Count > 0)   keyCols.Add(string.Join(", ", equalityCols));
                    if (inequalityCols.Count > 0)  keyCols.Add(string.Join(", ", inequalityCols));

                    var suggestion = $"Impact {impact}%: CREATE INDEX ON {schema}.{table} ({string.Join(", ", keyCols)})";
                    if (includeCols.Count > 0)
                        suggestion += $" INCLUDE ({string.Join(", ", includeCols)})";

                    suggestions.Add(suggestion);
                }
            }
        }
        catch (Exception)
        {
            // Non-fatal — plan XML parsing failure must not abort metric capture.
        }

        return suggestions;
    }

    private static List<string> ColNames(XElement indexElement, XNamespace ns, string usage)
        => indexElement
            .Elements(ns + "ColumnGroup")
            .Where(g => g.Attribute("Usage")?.Value == usage)
            .SelectMany(g => g.Elements(ns + "Column"))
            .Select(c => c.Attribute("Name")?.Value ?? "")
            .Where(n => n.Length > 0)
            .ToList();
}
