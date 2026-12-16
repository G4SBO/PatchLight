using System.Globalization;
using System.Runtime.CompilerServices;
using PatchLight.Core;

namespace PatchLight.Tests;

// Tests compare English sentences and dates, so they run in English on any machine.
internal static class TestSetup
{
    [ModuleInitializer]
    internal static void English()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = english;
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentCulture = english;
        CultureInfo.CurrentUICulture = english;
        Text.UseEnglish();
    }
}
