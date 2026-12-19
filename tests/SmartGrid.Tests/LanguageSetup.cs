using System.Runtime.CompilerServices;
using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>The tests read the texts as they are written in the code, in Serbian; an installation speaks English unless told otherwise.</summary>
internal static class LanguageSetup
{
    [ModuleInitializer]
    internal static void Serbian()
    {
        Environment.SetEnvironmentVariable("Language", Lang.Source);
        Lang.Use(Lang.Source);
        // SMARTGRID_TEXTS_SEEN=file notes every text the tests ask for, also those the code names through a variable.
        if (Environment.GetEnvironmentVariable("SMARTGRID_TEXTS_SEEN") is { Length: > 0 } file)
        {
            Lang.Seen = new();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(Lang.Seen.Keys.Order(StringComparer.Ordinal).ToList(), SourceTexts.Json));
        }
    }
}
