using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace IngameComputer.Browser
{
    /// <summary>
    /// A settings file with a typing mistake can't be read as a whole. These look at its text to find out whether using a
    /// default instead could allow more than the owner chose, and keep the file safe. In doubt the answer is the careful
    /// one. No Vintage Story references.
    /// </summary>
    public static class SettingsFile
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>
        /// Is it certain that the setting isn't in the file with another value than <paramref name="value"/> (a regular
        /// expression)? <paramref name="text"/> is null when the file couldn't be read at all.
        /// </summary>
        public static bool IsOnly(string text, string name, string value)
        {
            if (text == null || text.Contains("\\u")) return false;
            int named = Regex.Matches(text, $@"\b{name}\b", Options).Count;
            return named == Regex.Matches(text, $@"\b{name}[""']?\s*:\s*{value}(?=\s*([,}}/]|$|[""'\w]))", Options).Count;
        }

        /// <summary>Is it certain that the server's file lists no allowed and no blocked websites?</summary>
        public static bool HasNoSiteLists(string text)
        {
            if (!IsOnly(text, "AllowedHosts", @"\[\s*\]") || !IsOnly(text, "BlockedHosts", @"\[\s*\]")) return false;
            // A misspelt name could be one of them.
            return Regex.Matches(text, @"(\w*hosts?)\b[""']?\s*:", Options).All(m =>
                new[] { "allowedhosts", "blockedhosts", "localhost" }.Contains(m.Groups[1].Value.ToLowerInvariant()));
        }

        /// <summary>
        /// Copy the file beside itself (name.bak, name.bak2...) before something is written over it. Returns the copy's
        /// path, or null if there is no file. Throws if there is no good copy in the end: then don't write.
        /// </summary>
        public static string KeepCopy(string path)
        {
            if (!File.Exists(path)) return null;
            for (int i = 1; i <= 99; i++)
            {
                string copy = path + ".bak" + (i == 1 ? "" : i.ToString());
                if (File.Exists(copy) || Directory.Exists(copy)) continue;
                File.Copy(path, copy, false);
                if (File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(path))) return copy;
                File.Delete(copy);
                throw new IOException("the copy " + Path.GetFileName(copy) + " is not complete");
            }
            throw new IOException("there are too many old copies of " + Path.GetFileName(path));
        }
    }
}
