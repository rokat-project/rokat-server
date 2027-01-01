using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Checks the installed database against the current provider-specific server model.</summary>
internal static partial class DatabaseSchemaInspector
{
    internal const string HistoryTable = "RokatSchemaHistory";
    internal const string HistoryCreateSql = """
        CREATE TABLE `RokatSchemaHistory` (
          `Version` INTEGER NOT NULL PRIMARY KEY,
          `State` VARCHAR(16) NOT NULL,
          `AppliedAt` VARCHAR(40) NOT NULL
        )
        """;

    internal static async Task<bool> IsCurrentSchemaAsync(RokatDbContext database, CancellationToken cancellationToken)
    {
        if (!database.Database.IsSqlite()) return await IsMariaDbCurrentAsync(database, cancellationToken);
        await using var referenceConnection = new SqliteConnection("Data Source=:memory:");
        await referenceConnection.OpenAsync(cancellationToken);
        await using var reference = new RokatDbContext(new DbContextOptionsBuilder<RokatDbContext>()
            .UseSqlite(referenceConnection).Options, forumLimits: database.ForumLimits);
        await reference.Database.EnsureCreatedAsync(cancellationToken);
        var expected = await ReadSqliteObjectsAsync(referenceConnection, cancellationToken);
        var actual = await ReadSqliteObjectsAsync(database.Database.GetDbConnection(), cancellationToken,
            database.Database.CurrentTransaction?.GetDbTransaction());
        return expected.SequenceEqual(actual);
    }

    /// <summary>Rejects altered history tables before reading the schema marker.</summary>
    internal static async Task<bool> IsHistoryValidAsync(DbConnection connection, bool sqlite,
        DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (sqlite)
        {
            await using var command = CreateCommand(connection, transaction, """
                SELECT type, name, sql FROM sqlite_schema
                WHERE tbl_name = @history AND name NOT GLOB 'sqlite_*' ORDER BY type, name
                """);
            AddParameter(command, "@history", HistoryTable);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != "table" ||
                reader.GetString(1) != HistoryTable ||
                reader.GetString(2).ReplaceLineEndings("\n") != HistoryCreateSql.ReplaceLineEndings("\n"))
                return false;
            return !await reader.ReadAsync(cancellationToken);
        }

        var tables = await ReadRowsAsync(connection, """
            SELECT TABLE_TYPE, ENGINE, TABLE_COLLATION FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @history
            """, 3, cancellationToken);
        if (tables.Count != 1 || tables[0][0] != "BASE TABLE" || tables[0][1] != "InnoDB" ||
            tables[0][2] != "utf8mb4_nopad_bin") return false;

        var columns = await ReadRowsAsync(connection, """
            SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, EXTRA, COLLATION_NAME, ORDINAL_POSITION
            FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @history
            """, 7, cancellationToken);
        var expected = new[]
        {
            Join("version", "int", "NO", "", "", "", "1"),
            Join("state", "varchar(16)", "NO", "", "", "utf8mb4_nopad_bin", "2"),
            Join("appliedat", "varchar(40)", "NO", "", "", "utf8mb4_nopad_bin", "3")
        };
        if (!expected.ToHashSet(StringComparer.Ordinal).SetEquals(columns.Select(row =>
                Join(row[0].ToLowerInvariant(), NormalizeType(row[1]), row[2], NormalizeDefault(row[3]),
                    row[4].ToLowerInvariant(), row[5], row[6])))) return false;

        var indexes = await ReadRowsAsync(connection, """
            SELECT INDEX_NAME, NON_UNIQUE, SEQ_IN_INDEX, COLUMN_NAME, SUB_PART FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @history
            """, 5, cancellationToken);
        if (indexes.Count != 1 || !indexes[0][0].Equals("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
            indexes[0][1] != "0" || indexes[0][2] != "1" ||
            !indexes[0][3].Equals("Version", StringComparison.OrdinalIgnoreCase) || indexes[0][4] != "") return false;

        await using var constraints = CreateCommand(connection, null, """
            SELECT
              (SELECT COUNT(*) FROM information_schema.TRIGGERS
               WHERE TRIGGER_SCHEMA = DATABASE() AND EVENT_OBJECT_TABLE = @history) +
              (SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS
               WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = @history AND CONSTRAINT_TYPE <> 'PRIMARY KEY') +
              (SELECT COUNT(*) FROM information_schema.KEY_COLUMN_USAGE
               WHERE REFERENCED_TABLE_SCHEMA = DATABASE() AND REFERENCED_TABLE_NAME = @history)
            """);
        AddParameter(constraints, "@history", HistoryTable);
        return Convert.ToInt64(await constraints.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0;
    }

    internal static async Task<bool> HasTransactionalStorageAsync(DbConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, null, """
            SELECT @@SESSION.default_storage_engine = 'InnoDB' AND NOT EXISTS (
              SELECT 1 FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE()
                AND TABLE_TYPE = 'BASE TABLE' AND (ENGINE IS NULL OR ENGINE <> 'InnoDB'))
            """);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    internal static async Task<bool> HasApplicationObjectsAsync(DbConnection connection, bool sqlite,
        DbTransaction? transaction, CancellationToken cancellationToken)
    {
        var sql = sqlite
            ? "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' AND NOT (type = 'table' AND name = @history)"
            : "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME <> @history";
        await using var command = CreateCommand(connection, transaction, sql);
        AddParameter(command, "@history", HistoryTable);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<List<string>> ReadSqliteObjectsAsync(DbConnection connection,
        CancellationToken cancellationToken, DbTransaction? transaction = null)
    {
        const string sql = """
            SELECT type, name, tbl_name, sql FROM sqlite_schema
            WHERE name NOT GLOB 'sqlite_*' AND NOT (type = 'table' AND name = @history)
            ORDER BY type, name
            """;
        await using var command = CreateCommand(connection, transaction, sql);
        AddParameter(command, "@history", HistoryTable);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var fields = new string[4];
            for (var index = 0; index < fields.Length; index++)
                fields[index] = reader.IsDBNull(index) ? "" : reader.GetString(index).ReplaceLineEndings("\n");
            result.Add(string.Join('\u001f', fields));
        }
        return result;
    }

    private static async Task<bool> IsMariaDbCurrentAsync(RokatDbContext database,
        CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        await using var caseCommand = CreateCommand(connection, null, "SELECT @@lower_case_table_names");
        var caseMode = Convert.ToInt32(await caseCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        var comparer = caseMode == 0 ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var tables = database.GetService<IDesignTimeModel>().Model.GetRelationalModel().Tables.ToArray();
        var expectedTables = tables.Select(table => table.Name).ToHashSet(comparer);
        var actualTables = await ReadRowsAsync(connection, """
            SELECT TABLE_NAME, TABLE_TYPE, ENGINE, TABLE_COLLATION FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME <> @history
            """, 4, cancellationToken);
        if (actualTables.Any(row => row[1] != "BASE TABLE" || row[2] != "InnoDB" ||
                                    row[3] != "utf8mb4_nopad_bin") ||
            !expectedTables.SetEquals(actualTables.Select(row => row[0])))
            return false;

        var actualColumns = await ReadRowsAsync(connection, """
            SELECT TABLE_NAME, COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, GENERATION_EXPRESSION, COLUMN_DEFAULT,
                   COLLATION_NAME, EXTRA FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME <> @history
            """, 8, cancellationToken);
        var expectedColumnSet = tables.SelectMany(table => table.Columns.Select(column =>
            Join(TableIdentifier(table.Name), column.Name.ToLowerInvariant(), NormalizeType(column.StoreType),
                column.IsNullable || column.ComputedColumnSql is not null ? "YES" : "NO",
                NormalizeExpression(column.ComputedColumnSql ?? ""),
                NormalizeDefault(FormatDefault(column)),
                ExpectedCollation(column), HasIdentity(column) ? "identity" : "")));
        var actualColumnSet = actualColumns.Select(row =>
            Join(TableIdentifier(row[0]), row[1].ToLowerInvariant(), NormalizeType(row[2]), row[3],
                NormalizeExpression(row[4]), NormalizeDefault(row[5]), row[6],
                row[7].Contains("auto_increment", StringComparison.OrdinalIgnoreCase) ? "identity" : ""));
        if (!expectedColumnSet.ToHashSet(StringComparer.Ordinal).SetEquals(actualColumnSet))
            return false;

        await using (var triggers = CreateCommand(connection, null,
                         "SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE()"))
            if (Convert.ToInt64(await triggers.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                return false;

        var actualChecks = await ReadRowsAsync(connection, """
            SELECT TABLE_NAME, CONSTRAINT_NAME, CHECK_CLAUSE FROM information_schema.CHECK_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
            """, 3, cancellationToken);
        var expectedChecks = tables.SelectMany(table => table.CheckConstraints.Select(check =>
            Join(TableIdentifier(table.Name), (check.Name ?? "").ToLowerInvariant(), NormalizeExpression(check.Sql))));
        if (!expectedChecks.ToHashSet(StringComparer.Ordinal).SetEquals(actualChecks.Select(row =>
                Join(TableIdentifier(row[0]), row[1].ToLowerInvariant(), NormalizeExpression(row[2])))))
            return false;

        var actualIndexes = await ReadRowsAsync(connection, """
            SELECT TABLE_NAME, INDEX_NAME, NON_UNIQUE, SEQ_IN_INDEX, COLUMN_NAME, SUB_PART
            FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME <> @history
            ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX
            """, 6, cancellationToken);
        if (actualIndexes.Any(row => row[5].Length != 0)) return false;
        var actualIndexSet = actualIndexes.GroupBy(row => (Table: row[0], Name: row[1]))
            .Select(group => Join(group.Key.Table, group.First()[2] == "0" ? "unique" : "index",
                string.Join(',', group.Select(row => row[4])))).ToHashSet(comparer);
        var actualPrimaryKeys = actualIndexes.GroupBy(row => (Table: row[0], Name: row[1]))
            .Where(group => group.Key.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
            .Select(group => Join(group.Key.Table, string.Join(',', group.Select(row => row[4]))));
        var expectedPrimaryKeys = tables.Where(table => table.PrimaryKey is not null).Select(table =>
            Join(table.Name, string.Join(',', table.PrimaryKey!.Columns.Select(column => column.Name))));
        if (!expectedPrimaryKeys.ToHashSet(comparer).SetEquals(actualPrimaryKeys)) return false;
        var expectedIndexSet = new HashSet<string>(comparer);
        var foreignKeyIndexes = new HashSet<string>(comparer);
        foreach (var table in tables)
        {
            foreach (var constraint in table.UniqueConstraints)
                expectedIndexSet.Add(Join(table.Name, "unique", string.Join(',', constraint.Columns.Select(c => c.Name))));
            foreach (var index in table.Indexes)
                expectedIndexSet.Add(Join(table.Name, index.IsUnique ? "unique" : "index",
                    string.Join(',', index.Columns.Select(c => c.Name))));
            foreach (var foreignKey in table.ForeignKeyConstraints)
                foreignKeyIndexes.Add(Join(table.Name, "index", string.Join(',', foreignKey.Columns.Select(c => c.Name))));
        }
        // InnoDB may create an additional non-unique index for a foreign key.
        if (!expectedIndexSet.IsSubsetOf(actualIndexSet) ||
            actualIndexSet.Except(expectedIndexSet, comparer).Any(index => !foreignKeyIndexes.Contains(index)))
            return false;

        var actualForeignKeys = await ReadRowsAsync(connection, """
            SELECT k.TABLE_NAME, k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_NAME,
                   k.REFERENCED_COLUMN_NAME, r.DELETE_RULE, r.UPDATE_RULE, k.REFERENCED_TABLE_SCHEMA
            FROM information_schema.KEY_COLUMN_USAGE k
            JOIN information_schema.REFERENTIAL_CONSTRAINTS r
              ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.TABLE_NAME = k.TABLE_NAME
             AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME
            WHERE k.TABLE_SCHEMA = DATABASE() AND k.TABLE_NAME <> @history
              AND k.REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME, k.ORDINAL_POSITION
            """, 8, cancellationToken);
        // A restored copy can contain a valid-looking key that still points to the source database.
        if (actualForeignKeys.Any(row => !comparer.Equals(row[7], connection.Database))) return false;
        var actualKeys = actualForeignKeys.GroupBy(row => (Table: row[0], Name: row[1])).Select(group =>
            Join(group.Key.Table, string.Join(',', group.Select(row => row[2])), group.First()[3],
                string.Join(',', group.Select(row => row[4])), NormalizeAction(group.First()[5]),
                NormalizeAction(group.First()[6])));
        var expectedKeys = tables.SelectMany(table => table.ForeignKeyConstraints.Select(key =>
            Join(table.Name, string.Join(',', key.Columns.Select(c => c.Name)), key.PrincipalTable.Name,
                string.Join(',', key.PrincipalColumns.Select(c => c.Name)), NormalizeAction(key.OnDeleteAction.ToString()),
                "noaction")));
        return expectedKeys.ToHashSet(comparer).SetEquals(actualKeys);

        string TableIdentifier(string name) => caseMode == 0 ? name : name.ToLowerInvariant();
    }

    private static async Task<List<string[]>> ReadRowsAsync(DbConnection connection, string sql, int count,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, null, sql);
        AddParameter(command, "@history", HistoryTable);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<string[]>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new string[count];
            for (var index = 0; index < count; index++)
                values[index] = reader.IsDBNull(index)
                    ? "" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
            rows.Add(values);
        }
        return rows;
    }

    private static string NormalizeType(string type) =>
        IntegerWidth().Replace(type.ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal), "$1");

    private static string ExpectedCollation(IColumn column)
    {
        var type = column.StoreType.ToLowerInvariant();
        return type.StartsWith("char", StringComparison.Ordinal) || type.StartsWith("varchar", StringComparison.Ordinal) ||
               type.Contains("text", StringComparison.Ordinal)
            ? column.Collation ?? "utf8mb4_nopad_bin"
            : "";
    }

    private static bool HasIdentity(IColumn column) => column.PropertyMappings.Any(mapping =>
        mapping.Property.GetAnnotations().Any(annotation =>
            annotation.Name.EndsWith("ValueGenerationStrategy", StringComparison.Ordinal) &&
            annotation.Value?.ToString() == "IdentityColumn"));

    private static string FormatDefault(IColumn column)
    {
        if (column.DefaultValueSql is { } sql) return sql;
        if (column.DefaultValue is not { } value)
            return column.IsNullable || column.ComputedColumnSql is not null ? "NULL" : "";
        var mapping = column.StoreTypeMapping;
        if (mapping.Converter is { } converter && !mapping.ClrType.IsInstanceOfType(value))
            value = converter.ConvertFromProvider(value)!;
        return mapping.GenerateSqlLiteral(value);
    }

    private static string NormalizeDefault(string value)
    {
        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return "null";
        if (value.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return "1";
        if (value.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return "0";
        return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number.ToString("G29", CultureInfo.InvariantCulture)
            : value;
    }

    private static string NormalizeExpression(string expression)
    {
        // MariaDB changes whitespace and identifier quoting when storing generated columns.
        // Preserve string literals, including their case and whitespace.
        var result = new System.Text.StringBuilder(expression.Length);
        var quoted = false;
        for (var index = 0; index < expression.Length; index++)
        {
            var character = expression[index];
            if (quoted)
            {
                result.Append(character);
                switch (character)
                {
                    case '\\' when index + 1 < expression.Length:
                        result.Append(expression[++index]);
                        break;
                    case '\'':
                        if (index + 1 < expression.Length && expression[index + 1] == '\'')
                            result.Append(expression[++index]);
                        else
                            quoted = false;
                        break;
                }
            }
            else if (character == '\'')
            {
                quoted = true;
                result.Append(character);
            }
            else if (character != '`' && !char.IsWhiteSpace(character))
                result.Append(char.ToLowerInvariant(character));
        }
        return result.ToString();
    }

    private static string NormalizeAction(string action) => action.Replace(" ", "", StringComparison.Ordinal)
        .ToLowerInvariant() switch
    {
        "restrict" => "noaction",
        var value => value
    };

    private static string Join(params string[] values) => string.Join('\u001f', values);

    internal static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    [GeneratedRegex(@"\b(tinyint|smallint|mediumint|int|bigint)\(\d+\)")]
    private static partial Regex IntegerWidth();
}
