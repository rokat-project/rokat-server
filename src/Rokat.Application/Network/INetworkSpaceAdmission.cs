namespace Rokat.Application.Network;

/// <summary>Checks free disk space for a positive Network allocation without blocking reads or release.</summary>
public interface INetworkSpaceAdmission
{
    Task<bool> AllowsGrowthAsync(CancellationToken cancellationToken);
}
