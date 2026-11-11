namespace DrammenMJKConfig;

// The system config as the board holds it (EEPROM is the source of truth)
// and its mirror, SystemConfig.json. Sessions read the board's config here
// and store changes as SCU record lines (SystemConfigJson); the mirror is
// updated only once the board has accepted them.
sealed class SystemConfigStore(IArduinoDevice arduino, string mirrorPath = SystemConfigStore.DefaultPath)
{
    public const string DefaultPath = "SystemConfig.json";

    public SystemConfigFile LoadMirror() =>
        File.Exists(mirrorPath)
            ? SystemConfigJson.Load(mirrorPath)
            : new SystemConfigFile { Site = BoardConfig.SvbName, Svb = BoardConfig.SvbName };

    // Null (with a message) on timeout.
    public SystemConfigFile? Download()
    {
        var lines = arduino.SystemConfigDownload();
        if (lines == null) { Console.WriteLine("  Timeout reading config from the Arduino."); return null; }
        var file = new SystemConfigFile();
        SystemConfigJson.ApplyDownloadLines(file, lines);
        return file;
    }

    // Sends `lines` to the board; on success applies `mirror` to
    // SystemConfig.json. False (with a message) if the board refused.
    public bool Store(IReadOnlyCollection<string> lines, Action<SystemConfigFile> mirror)
    {
        if (lines.Count > 0 && arduino.SystemConfigSend(lines) is { } error)
        {
            Console.WriteLine($"  Arduino refused the config ({error}) -- nothing stored, SystemConfig.json unchanged.");
            return false;
        }
        var file = LoadMirror();
        mirror(file);
        SystemConfigJson.Save(file, mirrorPath);
        return true;
    }
}
