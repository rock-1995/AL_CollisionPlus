using BepInEx.Configuration;

namespace ALCollisionPlus;

internal static class CollisionConfigMigration
{
    internal const string Switches = "01 Switches";
    internal const string Physics = "02 Native Physics";
    internal const string Ground = "02C Breast Ground";
    internal const string Performance = "03 Performance";
    internal const string Advanced = "04 Advanced";

    internal static void Migrate(ConfigFile config)
    {
        string path = config.ConfigFilePath;
        if (!File.Exists(path)) return;

        var preamble = new List<string>();
        var legacy = new List<string>();
        var current = new List<string>();
        var destination = preamble;
        foreach (string line in File.ReadLines(path))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                string section = trimmed[1..^1];
                int separator = section.IndexOf(" / ", StringComparison.Ordinal);
                if (separator >= 0 && section[..separator] is
                    Switches or Physics or Ground or Performance or Advanced or "02 Tuning" or "02B Breast Body")
                {
                    destination = legacy;
                    destination.Add($"[{section[..separator]}]");
                    continue;
                }

                destination = current;
            }
            destination.Add(line);
        }

        if (legacy.Count == 0) return;

        // BepInEx uses the last occurrence of a key. Give existing English sections precedence.
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temporaryPath, preamble.Concat(legacy).Concat(current));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        config.Reload();
    }
}
