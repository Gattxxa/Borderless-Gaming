using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using BorderlessGaming.Logic.Models;
using BorderlessGaming.Logic.System;
using ProtoBuf;

namespace BorderlessGaming.Logic.Windows
{
    public static class Security
    {
        private static readonly byte[] Salt = {0x33, 0x92, 0x91, 0x12, 0x28, 0x19};

        public static byte[] Encrypt(byte[] plainText)
        {
            return ProtectedData.Protect(plainText, Salt, DataProtectionScope.CurrentUser);
        }

        public static byte[] Decrypt(byte[] cipher)
        {
            return ProtectedData.Unprotect(cipher, Salt, DataProtectionScope.CurrentUser);
        }

        /// <summary>
        ///     Encrypts the config file, I've seen a trend of people mining the Borderless Gaming favorites list for heuristics.
        /// </summary>
        /// <param name="instance"></param>
        public static void SaveConfig(Config instance)
        {
            using (var memoryStream = new MemoryStream())
            {
                Serializer.Serialize(memoryStream, instance);
                // write to a temp file first and swap it in, so a crash mid-write can't leave a half-written config
                var tempPath = AppEnvironment.ConfigPath + ".tmp";
                File.WriteAllBytes(tempPath, memoryStream.ToArray());
                if (!File.Exists(AppEnvironment.ConfigPath))
                {
                    File.Move(tempPath, AppEnvironment.ConfigPath);
                    return;
                }
                try
                {
                    File.Replace(tempPath, AppEnvironment.ConfigPath, AppEnvironment.ConfigPath + ".bak", true);
                }
                catch (Exception)
                {
                    // File.Replace isn't supported everywhere (e.g. some network/FAT drives)
                    File.Copy(AppEnvironment.ConfigPath, AppEnvironment.ConfigPath + ".bak", true);
                    File.Copy(tempPath, AppEnvironment.ConfigPath, true);
                    File.Delete(tempPath);
                }
            }
        }

        private static Config ReadConfig(string path)
        {
            using (var memoryStream = new MemoryStream(File.ReadAllBytes(path)))
            {
                return Serializer.Deserialize<Config>(memoryStream);
            }
        }


        public static Config LoadConfigFile()
        {
            // The file may be briefly locked (antivirus, backup tools): retry before giving up on it.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    return ReadConfig(AppEnvironment.ConfigPath);
                }
                catch (IOException)
                {
                    Thread.Sleep(200);
                }
                catch (Exception)
                {
                    break; // unreadable contents, retrying won't help
                }
            }

            // Fall back to the previous good copy written by SaveConfig.
            var backupPath = AppEnvironment.ConfigPath + ".bak";
            Config config = null;
            try
            {
                if (File.Exists(backupPath))
                {
                    config = ReadConfig(backupPath);
                }
            }
            catch (Exception)
            {
                config = null;
            }

            // Never delete the user's config: keep the unreadable file aside so favorites can still be recovered.
            try
            {
                if (File.Exists(AppEnvironment.ConfigPath))
                {
                    File.Copy(AppEnvironment.ConfigPath,
                        AppEnvironment.ConfigPath + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
                }
            }
            catch (Exception)
            {
                // ignored
            }

            config = config ?? new Config();
            SaveConfig(config);
            return config;
        }
    }
}