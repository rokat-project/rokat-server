using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Keeps case-insensitive literal name filters in SQL before counting and paging.</summary>
public sealed partial class RokatDbContext
{
    private const string SqliteNameFunction = "rokat_name_contains";

    public IQueryable<TEntity> WhereNameContains<TEntity>(IQueryable<TEntity> rows,
        Expression<Func<TEntity, string>> name, string term)
    {
        if (term.Length == 0) return rows;

        Expression<Func<string, bool>> matches;
        if (Database.GetDbConnection() is SqliteConnection connection)
        {
            // SQLite LIKE folds only ASCII, and .NET Regex case matching depends on the current culture.
            connection.CreateFunction<string, string, bool>(SqliteNameFunction,
                static (value, query) => value.Contains(query, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            matches = value => SqliteNameContains(value, term);
        }
        else
        {
            // MariaDB uses binary collations. Its REGEXP can ignore case without treating the input as a pattern.
            var pattern = "(?i)" + Regex.Escape(term);
            matches = value => Regex.IsMatch(value, pattern);
        }

        return rows.Where(Expression.Lambda<Func<TEntity, bool>>(Expression.Invoke(matches, name.Body), name.Parameters));
    }

    [DbFunction(SqliteNameFunction, IsBuiltIn = true)]
    private static bool SqliteNameContains(string value, string term) => throw new NotSupportedException();
}
