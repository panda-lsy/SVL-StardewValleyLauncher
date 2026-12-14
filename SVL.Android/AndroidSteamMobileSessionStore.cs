using System.Security.Cryptography;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using CipherMode = Javax.Crypto.CipherMode;

namespace SVL.Android;

internal static class AndroidSteamMobileSessionStore
{
    internal static ISteamMobileSessionStore Create()
    {
        var directory = global::Android.App.Application.Context.NoBackupFilesDir?.AbsolutePath
            ?? throw new IOException("Android 会话存储暂不可用。");
        return new SteamMobileSessionStore(Path.Combine(directory, "svl-steam-session.bin"), new KeystoreCipher());
    }

    private sealed class KeystoreCipher : ISteamMobileSessionCipher
    {
        private const string Provider = "AndroidKeyStore";
        private const string Alias = "io.qzz.svl.steam-refresh-session-v1";
        private const string Transformation = "AES/GCM/NoPadding";
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private static readonly byte[] Context = "SVL Android Steam refresh session v1"u8.ToArray();

        public byte[] Encrypt(byte[] plaintext)
        {
            using var store = OpenKeyStore();
            using var key = store.GetKey(Alias, null) ?? CreateKey();
            using var cipher = Cipher.GetInstance(Transformation) ?? throw new CryptographicException("Android 加密引擎暂不可用。");
            cipher.Init(CipherMode.EncryptMode, key);
            cipher.UpdateAAD(Context);
            var nonce = cipher.GetIV();
            if (nonce is not { Length: NonceSize }) throw new CryptographicException("Steam 会话加密参数无效。");
            var data = cipher.DoFinal(plaintext) ?? throw new CryptographicException("Android 加密未返回会话数据。");
            var result = new byte[NonceSize + data.Length];
            nonce.CopyTo(result, 0);
            data.CopyTo(result, NonceSize);
            return result;
        }

        public byte[] Decrypt(byte[] ciphertext)
        {
            if (ciphertext.Length <= NonceSize + TagSize) throw new CryptographicException("Steam 会话密文不完整。");
            try
            {
                using var store = OpenKeyStore();
                using var key = store.GetKey(Alias, null)
                    ?? throw new CryptographicException("本机 Steam 会话密钥已失效。");
                using var cipher = Cipher.GetInstance(Transformation) ?? throw new CryptographicException("Android 加密引擎暂不可用。");
                using var parameters = new GCMParameterSpec(TagSize * 8, ciphertext[..NonceSize]);
                cipher.Init(CipherMode.DecryptMode, key, parameters);
                cipher.UpdateAAD(Context);
                return cipher.DoFinal(ciphertext, NonceSize, ciphertext.Length - NonceSize)
                    ?? throw new CryptographicException("Android 解密未返回会话数据。");
            }
            catch (Exception ex) when (ex is AEADBadTagException or KeyPermanentlyInvalidatedException)
            {
                throw new CryptographicException("Steam 会话密文或本机密钥已失效。");
            }
        }

        public void ForgetKey()
        {
            using var store = OpenKeyStore();
            if (store.ContainsAlias(Alias)) store.DeleteEntry(Alias);
        }

        private static KeyStore OpenKeyStore()
        {
            var store = KeyStore.GetInstance(Provider) ?? throw new CryptographicException("Android 密钥库暂不可用。");
            try
            {
                store.Load(null, null);
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }

        private static IKey CreateKey()
        {
            using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)
                ?? throw new CryptographicException("Android 密钥生成器暂不可用。");
            using var builder = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
            builder.SetKeySize(256);
            builder.SetBlockModes(KeyProperties.BlockModeGcm);
            builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
            builder.SetRandomizedEncryptionRequired(true);
            using var parameters = builder.Build();
            generator.Init(parameters);
            return generator.GenerateKey() ?? throw new CryptographicException("Android 密钥生成失败。");
        }
    }
}
