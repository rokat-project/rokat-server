namespace Rokat.Application.Security;

/// <summary>Normalizes exact IPv4 and IPv6 addresses before durable ban matching.</summary>
public static class IpAddressCanonicalizer
{
    /// <summary>Normalizes an exact IPv4/IPv6 address without supporting CIDR or ranges.</summary>
    public static string CanonicalIp(string value)
    {
        if (!System.Net.IPAddress.TryParse(value.Trim(), out var address))
            throw new ArgumentException("The exact IP address is invalid.", nameof(value));
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.ToString();
    }
}
