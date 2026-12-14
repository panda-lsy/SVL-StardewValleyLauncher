using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamKit2;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class SteamMobileSessionStoreTests
{
    [TestMethod]
    public void ReadsOnlyEncryptedSessionAcrossRestartAndClearsOnSignOut()
    {
        WithPrivateFile(path =>
        {
            const string account = "offline-test-account";
            const string token = "offline-test-refresh-token";
            using var deviceKey = new TestDeviceCipher();
            var sessionStore = new SteamMobileSessionStore(path, deviceKey);
            Assert.IsNull(sessionStore.Read());
            sessionStore.Write(new SteamMobileRefreshSession(account, token, 7));
            var onDisk = File.ReadAllBytes(path);
            Assert.AreEqual(-1, onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(account)));
            Assert.AreEqual(-1, onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)));

            var restartedStore = new SteamMobileSessionStore(path, deviceKey);
            var restored = restartedStore.Read();
            Assert.IsNotNull(restored);
            Assert.AreEqual(account, restored.AccountName);
            Assert.AreEqual(token, restored.RefreshToken);
            Assert.AreEqual(7UL, restored.SteamId);

            restartedStore.Clear();
            Assert.IsFalse(File.Exists(path));
            Assert.IsTrue(deviceKey.ForgotKey);
            Assert.IsNull(restartedStore.Read());
        });
    }

    [TestMethod]
    public void CorruptedCiphertextIsDiscardedAndTransientKeyErrorPreservesRecord()
    {
        WithPrivateFile(path =>
        {
            using var deviceKey = new TestDeviceCipher();
            var store = new SteamMobileSessionStore(path, deviceKey);
            store.Write(new SteamMobileRefreshSession("offline-test-account", "offline-test-refresh-token", 7));
            var original = File.ReadAllBytes(path);

            deviceKey.TemporarilyUnavailable = true;
            Assert.ThrowsException<IOException>(() => store.Read());
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            Assert.IsFalse(deviceKey.ForgotKey);
            deviceKey.TemporarilyUnavailable = false;

            original[^1] ^= 1;
            File.WriteAllBytes(path, original);
            Assert.IsNull(store.Read());
            Assert.IsFalse(File.Exists(path));
            Assert.IsTrue(deviceKey.ForgotKey);
        });
    }

    [TestMethod]
    [DataRow(EResult.Expired, true)]
    [DataRow(EResult.Revoked, true)]
    [DataRow(EResult.InvalidPassword, true)]
    [DataRow(EResult.Fail, false)]
    [DataRow(EResult.AccessDenied, false)]
    [DataRow(EResult.NoConnection, false)]
    [DataRow(EResult.Timeout, false)]
    [DataRow(EResult.TryAnotherCM, false)]
    [DataRow(EResult.ServiceUnavailable, false)]
    public void ClearsOnlyExplicitlyRejectedRefreshTokens(EResult result, bool expected)
    {
        Assert.AreEqual(expected, SteamMobileRefreshSession.IsInvalidTokenResult(result));
    }

    private static void WithPrivateFile(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("svl-steam-session-test-");
        try { test(Path.Combine(directory.FullName, "session.bin")); }
        finally { directory.Delete(recursive: true); }
    }

    // Tests exercise the same record format and failure handling as production without Android or Steam.
    private sealed class TestDeviceCipher : ISteamMobileSessionCipher, IDisposable
    {
        private readonly AesGcm _cipher = new(RandomNumberGenerator.GetBytes(32), 16);
        public bool TemporarilyUnavailable { get; set; }
        public bool ForgotKey { get; private set; }

        public byte[] Encrypt(byte[] plaintext)
        {
            var result = new byte[12 + 16 + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            _cipher.Encrypt(result.AsSpan(0, 12), plaintext, result.AsSpan(28), result.AsSpan(12, 16));
            return result;
        }

        public byte[] Decrypt(byte[] ciphertext)
        {
            if (TemporarilyUnavailable) throw new IOException("Simulated device key unavailable");
            var result = new byte[ciphertext.Length - 28];
            _cipher.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(28), ciphertext.AsSpan(12, 16), result);
            return result;
        }

        public void ForgetKey() => ForgotKey = true;
        public void Dispose() => _cipher.Dispose();
    }
}
