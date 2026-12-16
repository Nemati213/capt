using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Capt.Core;

public interface IApiKeyStore
{
    /// <summary>Returns the stored key, or an empty string when none is saved.</summary>
    string Load();

    /// <summary>Saves the key. An empty key deletes the stored entry.</summary>
    void Save(string key);
}

/// <summary>
/// Keeps a provider key in Windows Credential Manager as a generic credential for the current user.
/// Windows encrypts it with the user's logon secrets, so no prompt appears on read.
/// </summary>
public sealed class CredentialKeyStore(string target = CredentialKeyStore.DefaultTarget) : IApiKeyStore
{
    public const string DefaultTarget = "local.capt.Capt.openrouter";
    public const string GeminiTarget = "local.capt.Capt.gemini";
    private const string UserName = "api-key";
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public string Load()
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return "";
            throw Failure(error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero) return "";
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new KeyStoreException("Ошибка диспетчера учётных данных Windows. Сохранённый ключ повреждён.");
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        finally
        {
            CredFree(handle);
        }
    }

    public void Save(string key)
    {
        if (key.Length == 0)
        {
            if (!CredDelete(target, CredTypeGeneric, 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorNotFound) throw Failure(error);
            }
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(key);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = target == GeminiTarget ? "Capt — Gemini" : "Capt — OpenRouter",
                CredentialBlobSize = bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = UserName
            };
            if (!CredWrite(ref credential, 0)) throw Failure(Marshal.GetLastWin32Error());
        }
        finally
        {
            // Wipe the plain-text copies before releasing them.
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            Array.Clear(bytes);
        }
    }

    private static KeyStoreException Failure(int error) =>
        new($"Ошибка диспетчера учётных данных Windows. {new Win32Exception(error).Message}");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}

public sealed class KeyStoreException(string message) : Exception(message);
