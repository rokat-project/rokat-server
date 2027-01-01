namespace Rokat.Domain.Channels;

/// <summary>Associates a profile with one of its persistent roles.</summary>
public sealed class UserRole
{
    private UserRole()
    {
    }

    public UserRole(Guid userId, Guid roleId)
    {
        if (userId == Guid.Empty || roleId == Guid.Empty)
            throw new ArgumentException("User and role identities are required.");

        UserId = userId;
        RoleId = roleId;
    }

    public Guid UserId { get; private set; }
    public Guid RoleId { get; private set; }
}
