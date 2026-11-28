using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;
using EdgeImeMemory.Installation;

internal static class InstallerCoreTests
{
    private static int Main(string[] args)
    {
        string package = args[0];
        JavaScriptSerializer json = new JavaScriptSerializer();
        Dictionary<string, object> manifest = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(package, "extension", "manifest.json")));
        if (Program.ExtensionId((string)manifest["key"]) != Program.ExpectedId) throw new Exception("Extension ID does not match native registration.");
        string temp = Path.Combine(Path.GetTempPath(), "EdgeImeMemory-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string source = Path.Combine(temp, "source");
            string destination = Path.Combine(temp, "destination");
            Directory.CreateDirectory(Path.Combine(source, "nested"));
            File.WriteAllText(Path.Combine(source, "nested", "test.txt"), "Chinese text: 中文");
            Program.CopyDirectory(source, destination);
            if (File.ReadAllText(Path.Combine(destination, "nested", "test.txt")) != "Chinese text: 中文") throw new Exception("Copy failed.");
            Program.CopyDirectory(destination, destination);
            if (!Program.IsInside(Path.Combine(destination, "nested", "test.txt"), destination)) throw new Exception("Owned path rejected.");
            if (Program.IsInside(Path.Combine(destination + "-other", "test.txt"), destination)) throw new Exception("Sibling path accepted.");
            if (Program.IsInside(Path.Combine(destination, "..", "elsewhere", "test.txt"), destination)) throw new Exception("Traversal accepted.");
            Console.WriteLine("5 installer integrity checks passed; no Windows registry or UI called.");
            return 0;
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }
}
