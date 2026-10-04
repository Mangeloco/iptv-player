using System.IO;
using System.Security.Cryptography;
using System.Text;
using IptvPlayer.Models;
using Newtonsoft.Json;

namespace IptvPlayer.Services
{
    // Saves connection profiles locally. Passwords are encrypted with Windows DPAPI
    // (tied to the current Windows user account) - never stored in plain text.
    public static class ProfileStore
    {
        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "IptvPlayer", "profiles.json");

        public static List<SavedProfile> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<SavedProfile>();
                var json = File.ReadAllText(FilePath);
                return JsonConvert.DeserializeObject<List<SavedProfile>>(json) ?? new List<SavedProfile>();
            }
            catch
            {
                return new List<SavedProfile>();
            }
        }

        public static void Save(List<SavedProfile> profiles)
        {
            var dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonConvert.SerializeObject(profiles, Formatting.Indented));
        }

        public static void Upsert(SavedProfile profile)
        {
            var list = Load();
            var existing = list.FirstOrDefault(p =>
                string.Equals(p.ServerUrl, profile.ServerUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Username, profile.Username, StringComparison.Ordinal));
            if (existing != null) list.Remove(existing);
            list.Insert(0, profile);
            Save(list);
        }

        public static void Remove(SavedProfile profile)
        {
            var list = Load();
            list.RemoveAll(p =>
                string.Equals(p.ServerUrl, profile.ServerUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Username, profile.Username, StringComparison.Ordinal));
            Save(list);
        }

        public static string Encrypt(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            var bytes = Encoding.UTF8.GetBytes(plain);
            var enc = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string Decrypt(string encB64)
        {
            if (string.IsNullOrEmpty(encB64)) return "";
            try
            {
                var bytes = Convert.FromBase64String(encB64);
                var dec = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            }
            catch
            {
                return "";
            }
        }
    }
}
