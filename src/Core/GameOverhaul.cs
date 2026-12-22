using System.Security.Cryptography;

namespace Dmm;

// RN replaces game data, so it is checked separately from the plugin lock.
public static class GameOverhaul
{
    private const string Assembly = "96D50FFA00378F37CC8CDDBABA879404F9D9AB98C0B621CB44027A56F4D0B099";
    private const string Resources = "C791450C855F0D0F33FE31EB52BD40028EA59652A37EED0CB9F07F15860A112F";

    public static string Detect(string root)
    {
        string data = Path.Combine(root, "Darkwood_Data");
        bool code = Matches(Path.Combine(data, "Managed", "Assembly-CSharp.dll"), Assembly);
        bool assets = Matches(Path.Combine(data, "resources.assets"), Resources);
        if (code != assets)
            throw new InvalidOperationException("重现的噩梦文件不匹配，请同时安装或还原两个文件。 Reoccurring Nightmare 1.1g requires matching Assembly-CSharp.dll and resources.assets.");
        return code ? "RN-1.1g" : "unrecognized";
    }

    private static bool Matches(string path, string expected)
    {
        if (!File.Exists(path)) return false;
        Fs.Guard(path);
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == expected;
    }
}
