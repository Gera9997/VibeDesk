using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VibeDesk.Security
{
    /// <summary>
    /// Encrypts and decrypts local secrets on disk using Windows DPAPI (CurrentUser scope).
    /// </summary>
    public static class DpapiStorage
    {
        private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("VibeDesk_DPAPI_Entropy_v1");

        public static byte[] Protect(byte[] plaintext)
        {
            if (plaintext == null) throw new ArgumentNullException(nameof(plaintext));
            return ProtectedData.Protect(plaintext, AppEntropy, DataProtectionScope.CurrentUser);
        }

        public static byte[] Unprotect(byte[] protectedBytes)
        {
            if (protectedBytes == null) throw new ArgumentNullException(nameof(protectedBytes));
            return ProtectedData.Unprotect(protectedBytes, AppEntropy, DataProtectionScope.CurrentUser);
        }

        public static void SaveProtectedBytes(string filePath, byte[] plaintext)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] encrypted = Protect(plaintext);
            File.WriteAllBytes(filePath, encrypted);
        }

        public static byte[]? LoadProtectedBytes(string filePath)
        {
            if (!File.Exists(filePath)) return null;
            byte[] encrypted = File.ReadAllBytes(filePath);
            if (encrypted.Length == 0) return null;
            return Unprotect(encrypted);
        }

        public static void SaveProtectedText(string filePath, string text)
        {
            SaveProtectedBytes(filePath, Encoding.UTF8.GetBytes(text));
        }

        public static string? LoadProtectedText(string filePath)
        {
            byte[]? bytes = LoadProtectedBytes(filePath);
            return bytes == null ? null : Encoding.UTF8.GetString(bytes);
        }
    }
}
