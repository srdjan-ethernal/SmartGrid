using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace SmartGrid.Web.Installation;

/// <summary>The files that the installation makes for one server: its settings and the task that keeps the application running.</summary>
public static class ServerFiles
{
    public const string Settings = "podesavanja", NewSettings = "napravi-podesavanja", NewTask = "napravi-zadatak";

    /// <summary>For a trial: the equipment is only watched, the connection is encrypted and people sign in with two steps.</summary>
    /// <param name="root">The folder of the installation. The program, the settings, the data and the copies have their own folders in it.</param>
    public static string SettingsText(string root)
    {
        string Folder(params string[] parts) => JsonSerializer.Serialize(Path.Combine([root, .. parts]), Plain);
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return $$"""
            {
              // {{L("Adresa na kojoj aplikacija radi i njen sertifikat. Sertifikat izdaje vaša služba za računare, kao .pfx datoteku.")}}
              "Kestrel": {
                "Endpoints": {
                  "Https": {
                    "Url": "https://*:443",
                    "Certificate": {
                      "Path": {{Folder("podesavanja", "sertifikat.pfx")}},
                      "Password": ""
                    }
                  }
                }
              },

              "Security": {
                "RequireHttps": true,
                // {{L("Operators: lozinka i kod sa telefona za dispečere i administratore. All: za sve.")}}
                "TwoFactor": "Operators",
                // {{L("Ključ za pečat dnevnika, napravljen samo za ovaj server. Prepišite ga na sigurno mesto: bez njega se stari dnevnik ne može proveriti.")}}
                "JournalKey": "{{key}}",
                // {{L("Mreže iz kojih se daju komande, na primer \"10.1.0.0/16\". Prazno: sa svakog računara.")}}
                "CommandNetworks": ""
              },

              // {{L("Sistem samo prati opremu i ne može da joj pošalje komandu. Za probu ostavite true.")}}
              "Scada": { "ReadOnly": true },

              // {{L("Za probu je dovoljna baza u jednoj datoteci. Za PostgreSQL umesto \"Path\" upišite \"Connection\".")}}
              "Database": { "Path": {{Folder("podaci", "dms.db")}} },

              // {{L("Dnevna kopija baze. Najbolje je da fascikla bude na drugom disku ili serveru, sa pravom upisa opisanim u uputstvu.")}}
              "Backup": { "Folder": {{Folder("kopije")}}, "Time": "02:30", "KeepDays": 14 },

              // {{L("Preko ove fascikle se aplikacija uredno zaustavlja.")}}
              "Service": { "Folder": {{Folder("podaci")}} }
            }

            """;
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The task starts with the computer, and every minute when the application is not running, so it also comes back after it
    /// has failed. It runs as NETWORK SERVICE, which has no password and few rights, and can still put copies on another server.
    /// </summary>
    public static string TaskText(string program, string settings)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        return new XDocument(new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", L("Ethernal Smart Grid. Zaustavlja se datotekom zaustavi.cmd, a ne odavde."))),
                new XElement(ns + "Triggers",
                    new XElement(ns + "BootTrigger", new XElement(ns + "Enabled", true)),
                    new XElement(ns + "TimeTrigger",
                        new XElement(ns + "Repetition", new XElement(ns + "Interval", "PT1M"), new XElement(ns + "StopAtDurationEnd", false)),
                        new XElement(ns + "StartBoundary", "2026-01-01T00:00:00"), new XElement(ns + "Enabled", true))),
                new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", "S-1-5-20"), new XElement(ns + "RunLevel", "LeastPrivilege"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", false), new XElement(ns + "StopIfGoingOnBatteries", false),
                    new XElement(ns + "AllowHardTerminate", true), new XElement(ns + "StartWhenAvailable", true),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", false), new XElement(ns + "Enabled", true), new XElement(ns + "Hidden", false),
                    new XElement(ns + "RunOnlyIfIdle", false), new XElement(ns + "WakeToRun", false),
                    // Without these two it would be stopped after three days, and it would run slower than other programs.
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"), new XElement(ns + "Priority", 5)),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec", new XElement(ns + "Command", program), new XElement(ns + "Arguments", $"--{Settings} \"{settings}\""),
                        new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(program)))))).ToString();
    }

    /// <summary>Never writes over settings that somebody has already filled in.</summary>
    public static int WriteSettings(string file, TextWriter output)
    {
        file = Path.GetFullPath(file);
        if (File.Exists(file))
        {
            output.WriteLine(L($"Podešavanja {file} već postoje i nisu menjana."));
            return 0;
        }
        var folder = Path.GetDirectoryName(file)!;
        return Write(file, SettingsText(Path.GetDirectoryName(folder) ?? folder), new UTF8Encoding(false), output);
    }

    public static int WriteTask(string file, string settings, TextWriter output) =>
        Write(Path.GetFullPath(file), TaskText(Environment.ProcessPath!, Path.GetFullPath(settings)), Encoding.Unicode, output);

    private static int Write(string file, string text, Encoding encoding, TextWriter output)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text, encoding);
            output.WriteLine(L($"Napravljeno: {file}"));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine(L($"Datoteka {file} nije napravljena.") + " " + ex.Message);
            return 1;
        }
    }
}
