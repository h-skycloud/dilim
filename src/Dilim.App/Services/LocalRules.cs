using System.Globalization;
using Dilim.Core.Localization;

namespace Dilim.App.Services;

/// <summary>Which countries' rules matter to the user: tools that follow them are only offered there.</summary>
internal static class LocalRules
{
    /// <summary>True when Dilim speaks Turkish or Windows is set to Türkiye.</summary>
    public static bool InTurkey(ILocalizer loc) => loc.Language == "tr" || RegionInfo.CurrentRegion.TwoLetterISORegionName == "TR";
}
