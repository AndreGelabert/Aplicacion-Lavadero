using System.Security.Claims;

namespace Firebase.Security;

public static class PermissionClaims
{
    public static bool Refresh(ClaimsIdentity identity, IEnumerable<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(permissions);

        var normalized = RolCatalogo.NormalizarPermisos(permissions);
        var current = RolCatalogo.NormalizarPermisos(
            identity.FindAll(PermisoClaim.Tipo).Select(claim => claim.Value));
        if (current.SequenceEqual(normalized, StringComparer.Ordinal))
            return false;

        foreach (var claim in identity.FindAll(PermisoClaim.Tipo).ToArray())
            identity.RemoveClaim(claim);
        foreach (var permission in normalized)
            identity.AddClaim(new Claim(PermisoClaim.Tipo, permission));
        return true;
    }

    public static bool RefreshRoleAndPermissions(ClaimsIdentity identity, string? role, IEnumerable<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(permissions);

        var changed = false;
        if (!string.IsNullOrWhiteSpace(role))
        {
            var currentRole = identity.FindFirst(ClaimTypes.Role)?.Value;
            if (!string.Equals(currentRole, role, StringComparison.Ordinal))
            {
                foreach (var claim in identity.FindAll(ClaimTypes.Role).ToArray())
                    identity.RemoveClaim(claim);
                identity.AddClaim(new Claim(ClaimTypes.Role, role));
                changed = true;
            }
        }

        if (Refresh(identity, permissions))
            changed = true;

        return changed;
    }
}
