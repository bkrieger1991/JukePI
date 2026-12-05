using JukePI.Shared.Localization;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace JukePI.WebApp.Localization;

/// <summary>
/// MudBlazor localizer backed by the active scoped <see cref="ILocalizer"/> JSON catalog.
/// Looks up keys prefixed with "Mud." (e.g. "Mud.MudDataGrid_Contains") and falls back to
/// MudBlazor's built-in English defaults when not explicitly overridden.
/// </summary>
public sealed class JukePiMudLocalizer : MudLocalizer
{
    private readonly ILocalizer _localizer;

    public JukePiMudLocalizer(ILocalizer localizer)
    {
        _localizer = localizer;
    }

    public override LocalizedString this[string key]
    {
        get
        {
            var catalogKey = $"Mud.{key}";
            var value = _localizer.Get(catalogKey);
            if (!value.StartsWith('[') || !value.EndsWith(']'))
            {
                return new LocalizedString(key, value, resourceNotFound: false);
            }

            return new LocalizedString(key, key, resourceNotFound: true);
        }
    }
}
