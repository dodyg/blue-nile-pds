using System.Security.Cryptography;
using BlueNilePds.Core.Crypto;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed class ActorKemKeys(ActorRepositoryProvider actors)
{
    private static readonly object RotationLock = new();

    public ECDiffieHellman? Open(string did) => OpenFile(GetPath(did));

    private static ECDiffieHellman? OpenFile(string path)
    {

        try
        {
            var stored = File.ReadAllBytes(path);
            try
            {
                return SpaceKem.ImportKey(stored);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(stored);
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public string? GetPublicKey(string did)
    {
        using var key = Open(did);
        return key is null ? null : SpaceKem.GetPublicKey(key);
    }

    public ECDiffieHellman? OpenPublished(string did, string? publishedKey)
    {
        if (publishedKey is null)
            return null;

        ConfirmPublication(did, publishedKey);
        var key = Open(did);
        if (key is not null && SpaceKem.GetPublicKey(key) == publishedKey)
            return key;

        key?.Dispose();
        return null;
    }

    public string EnsureLocalKey(string did)
    {
        if (!actors.Exists(did))
            throw new InvalidOperationException("An actor store is required to provision a KEM key.");

        var existing = GetPublicKey(did);
        if (existing is not null)
            return existing;

        using var pending = SpaceKem.CreateKey();
        return WriteOnce(GetPath(did), pending);
    }

    public void AssertPreserved(string did, string? proposedKey)
    {
        var key = GetPublicKey(did);
        if (key is not null && proposedKey != key && (proposedKey is null || proposedKey != GetPendingKey(did)))
            throw new Xrpc.XRPCError(new Xrpc.InvalidRequestErrorDetail("The PLC operation must preserve the actor's KEM key."));
    }

    public void StoreReservedKey(string did, ECDiffieHellman key)
    {
        if (WriteOnce(GetPath(did), key) != SpaceKem.GetPublicKey(key))
            throw new InvalidOperationException("The actor already holds a different KEM key.");
    }

    public string StageRotation(string did)
    {
        lock (RotationLock)
        {
            if (!actors.Exists(did))
                throw new InvalidOperationException("An actor store is required to rotate a KEM key.");

            var pending = GetPendingKey(did);
            if (pending is not null)
                return pending;

            using var key = SpaceKem.CreateKey();
            return WriteOnce(GetPendingPath(did), key);
        }
    }

    public string? GetPendingKey(string did)
    {
        using var key = OpenFile(GetPendingPath(did));
        return key is null ? null : SpaceKem.GetPublicKey(key);
    }

    public bool ConfirmPublication(string did, string? publishedKey)
    {
        lock (RotationLock)
        {
            if (publishedKey is null)
                return false;

            var pending = GetPendingKey(did);
            if (pending == publishedKey)
            {
                try
                {
                    File.Move(GetPendingPath(did), GetPath(did), overwrite: true);
                }
                catch (FileNotFoundException) when (GetPublicKey(did) == publishedKey)
                {
                    // Another request already completed this rotation.
                }
            }

            return GetPublicKey(did) == publishedKey;
        }
    }

    private string GetPendingPath(string did) => GetPath(did) + ".pending";

    private static string WriteOnce(string path, ECDiffieHellman key)
    {

        var scratch = path + "." + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var privateKey = key.ExportPkcs8PrivateKey();
        try
        {
            using (var file = new FileStream(scratch, options))
            {
                file.Write(privateKey);
                file.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(scratch, path);
                return SpaceKem.GetPublicKey(key);
            }
            catch (IOException) when (File.Exists(path))
            {
                using var existing = OpenFile(path) ?? throw new IOException("The actor KEM key disappeared during provisioning.");
                return SpaceKem.GetPublicKey(existing);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            File.Delete(scratch);
        }
    }

    private string GetPath(string did) => Path.Join(actors.GetLocation(did).Directory, "kem.pkcs8");
}
