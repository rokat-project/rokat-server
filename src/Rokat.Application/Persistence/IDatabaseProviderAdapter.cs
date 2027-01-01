namespace Rokat.Application.Persistence;

/// <summary>Identifies the selected database provider without exposing ORM configuration.</summary>
public interface IDatabaseProviderAdapter
{
    DatabaseProvider Provider { get; }
}
