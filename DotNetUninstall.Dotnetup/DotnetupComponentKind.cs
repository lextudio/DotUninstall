namespace DotNetUninstall.Dotnetup;

/// <summary>How a component reported by dotnetup maps onto the app's SDK/runtime vocabulary.</summary>
/// <param name="Type">Coarse group: <c>sdk</c> or <c>runtime</c>.</param>
/// <param name="SubType">Fine flavor used for badges, e.g. <c>aspnet-runtime</c>.</param>
/// <param name="RuntimeFlavor">Flavor as dotnetup names it in a runtime specification, if applicable.</param>
public sealed record DotnetupComponent(string Type, string SubType, string? RuntimeFlavor);

/// <summary>
/// Translates the component names dotnetup uses into the app's type/subtype vocabulary.
/// </summary>
/// <remarks>
/// <c>SDK</c> and <c>ASPNETCore</c> are confirmed from real dotnetup output. The .NET runtime and
/// Windows Desktop runtime names are taken from the documented component list and have not been
/// observed directly; anything unrecognized is rejected rather than guessed, so an unknown
/// component can never end up looking like a removable SDK.
/// </remarks>
public static class DotnetupComponentKind
{
    /// <summary>Recognized component names, compared case-insensitively.</summary>
    public static bool TryNormalize(string? component, out DotnetupComponent normalized)
    {
        normalized = default!;

        if (string.IsNullOrWhiteSpace(component))
        {
            return false;
        }

        switch (component.Trim().ToLowerInvariant())
        {
            // Confirmed in real output.
            case "sdk":
                normalized = new DotnetupComponent("sdk", "sdk", null);
                return true;

            case "aspnetcore":
            case "aspnet":
                normalized = new DotnetupComponent("runtime", "aspnet-runtime", "aspnetcore");
                return true;

            // Documented, not yet observed.
            case "runtime":
            case "dotnet":
                normalized = new DotnetupComponent("runtime", "runtime", "runtime");
                return true;

            case "windowsdesktop":
            case "desktop":
                normalized = new DotnetupComponent("runtime", "desktop-runtime", "windowsdesktop");
                return true;

            default:
                return false;
        }
    }
}
