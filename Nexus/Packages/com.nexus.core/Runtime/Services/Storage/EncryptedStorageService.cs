using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Core.Services;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nexus.Core.Services
{
    /// <summary>What <see cref="EncryptedStorageService"/> binds its storage seed to.</summary>
    public enum StorageKeyBinding
    {
        /// <summary>The device id (the default). Data restored from a backup on another phone reads as
        /// tampered and reverts to defaults.</summary>
        Device,

        /// <summary>The app id and salt only, so data restored from a backup on another phone stays readable.
        /// The first run in this mode takes over the seed the device-bound mode wrote on this phone, so
        /// existing data stays readable too. A copied save also opens on another phone, by design.</summary>
        App,
    }

    /// <summary>
    /// AES-256 Encrypted & Device-Bound Storage Service.
    /// Protects game saves against APK modification, XML editing, and save file sharing.
    ///
    /// R2026-H8 security note: the on-device seed is XOR-obfuscated with a key derived
    /// from <c>SystemInfo.deviceUniqueIdentifier</c> — a value any local attacker can
    /// read. This is defense-in-depth against CASUAL tampering (save editors, file
    /// sharing), NOT a barrier against a determined attacker with a rooted/jailbroken
    /// device. If your threat model includes root-level adversaries, back the seed with
    /// the platform keystore (Android Keystore / iOS Keychain) instead of PlayerPrefs.
    ///
    /// File format (version 3, current):
    ///   [VERSION:1 byte] [IV:16 bytes] [HMAC-SHA256:32 bytes] [AES-256 ciphertext:N bytes]
    ///   HMAC is computed over (IV || ciphertext || keyName) so a valid payload staged
    ///   under a different key's filename fails verification (F9 fix).
    ///
    /// Version 2 (read-only migration): same layout, but the HMAC covered only
    /// (IV || ciphertext) — files are re-encrypted to v3 on first read.
    ///
    /// Legacy format (version 1, no version byte, read-only migration; builds before 2026-07-31):
    ///   [IV:16 bytes] [HMAC-SHA256-truncated:16 bytes] [AES-256 or, before 2026-07-18, AES-128 ciphertext:N bytes]
    ///
    /// HMAC-SHA256 uses an independent key derived from the device-bound seed. On read,
    /// HMAC is verified first — tampered payloads are detected before decryption is even
    /// attempted.
    ///
    /// Review fixes (2026-08-01):
    /// - A1: save writes are now atomic (single overwrite-rename) — a crash can no
    ///   longer delete the previous save before the new one is in place.
    /// - A1b: the write-retry backoff no longer blocks the main thread with Sleep(10);
    ///   it yields instead.
    /// - A6: on-disk filenames are derived with FNV-1a (non-crypto, FIPS-safe) instead
    ///   of MD5; legacy MD5-named files are still readable and migrated on next save.
    /// - B1: file I/O was moved out of the shared lock so one slow read cannot stall
    ///   every other key operation.
    /// </summary>
    [Preserve]
    public class EncryptedStorageService : IPlayerPrefsService, IDisposable
    {
        /// <summary>Current on-disk format version (HMAC binds the key name).</summary>
        private const byte CurrentFormatVersion = 3;

        /// <summary>Pre-key-binding format; accepted read-only and migrated to v3 on read.</summary>
        private const byte LegacyV2FormatVersion = 2;

        /// <summary>Legacy format has no version prefix; detected by header length.</summary>
        private const int LegacyHeaderSize = 32; // 16 IV + 16 HMAC

        /// <summary>Current header size: 1 version + 16 IV + 32 HMAC = 49 bytes.</summary>
        private const int HeaderSize = 1 + 16 + 32;

        public bool AutoSave { get; set; } = false;

        private readonly byte[] _encryptionKey;
        private readonly byte[] _hmacKey;
        // Legacy AES-128 keys, retained ONLY for one-time save-data migration.
        private readonly byte[] _legacyEncryptionKey;
        private readonly byte[] _legacyHmacKey;
        private readonly string _storageFolderPath;
        private readonly ConcurrentDictionary<string, string> _filePathCache = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);
        private readonly HashSet<string> _dirtyKeys = new(StringComparer.Ordinal);
        // keys whose file is there but could not be read, until they are written, imported or deleted (issue #147)
        private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
        // Monotonic per-key generations make an out-of-lock disk write conditional: a
        // concurrent SetString/DeleteKey can never have its newer value hidden by an older
        // Save completion.
        private readonly Dictionary<string, long> _keyVersions = new(StringComparer.Ordinal);
        // Under _lock: keys whose import is committed but whose KeyImported has not finished (#505). A subscriber that writes its
        // own copy in that gap (the economy's flush) asks for them first, so it cannot write its old value over the import.
        // The values are the serials of the key's pending imports, so an import's end only forgets its own serial.
        private readonly Dictionary<string, List<long>> _unannouncedImports = new(StringComparer.Ordinal);

        private void ForgetImportLocked(string key, long serial)
        {
            if (!_unannouncedImports.TryGetValue(key, out List<long> serials)) return;
            serials.Remove(serial);
            if (serials.Count == 0) _unannouncedImports.Remove(key);
        }

        // Imports commit under this gate; a writer that must not be overtaken by one runs inside it (#505). Lock order: gate, then _writeLock, then _lock.
        private readonly object _importGate = new();

        public IDisposable HoldImports()
        {
            System.Threading.Monitor.Enter(_importGate);
            return _importHold ??= new ImportHold(_importGate);
        }

        private ImportHold _importHold;

        private sealed class ImportHold : IDisposable
        {
            private readonly object _gate;
            public ImportHold(object gate) { _gate = gate; }
            public void Dispose() => System.Threading.Monitor.Exit(_gate);
        }

        // Each import is handed out once: a second take must not apply the same import again over a later change. A key comes once
        // per pending import, so a caller that skips each notification of it once skips exactly the imports it took.
        public string[] TakeUnannouncedImportedKeys()
        {
            lock (_lock)
            {
                if (_unannouncedImports.Count == 0) return Array.Empty<string>();
                var keys = new List<string>();
                foreach (KeyValuePair<string, List<long>> pair in _unannouncedImports)
                    for (int i = 0; i < pair.Value.Count; i++) keys.Add(pair.Key);
                _unannouncedImports.Clear();
                return keys.ToArray();
            }
        }
        private long _importSerial;
        private long _mutationVersion;
        private readonly object _lock = new();
        private volatile bool _disposed;
        private bool _disposing;
        // The seed was created while save files written under the previous one existed (issue #166).
        private readonly bool _seedReplaced;
        private readonly HashSet<string> _reportedAfterDispose = new(StringComparer.Ordinal);

        // Serializes the atomic-write critical section (stage-to-temp + rename).
        // AutoSave writes and Save() batches can otherwise race on the SAME fixed temp
        // path (filePath + ".tmp"), interleaving File.WriteAllBytes and producing a
        // corrupt file that fails HMAC verification on the next read. A dedicated lock
        // (not _lock) keeps slow file I/O out of the cache/dirty-set critical section
        // (the B1 invariant) while making concurrent writes to one key atomic.
        private readonly object _writeLock = new();
        // #100: writes share crypto setup, but never share an in-flight payload. Reads
        // keep independent decryptors; no filesystem work holds this lock or _lock.
        private readonly object _encodeLock = new();
        private Aes _writeAes;
        private HMACSHA256 _writeHmac;
        private RandomNumberGenerator _writeRandom;
        private readonly byte[] _writeIV = new byte[16];
        private readonly Dictionary<string, byte[]> _encodedKeyNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Temp, string Backup)> _writePaths = new(StringComparer.Ordinal);

        private long BumpKeyVersionLocked(string key)
        {
            _keyVersions.TryGetValue(key, out long version);
            version++;
            _keyVersions[key] = version;
            _mutationVersion++;
            _unreadable.Remove(key); // every write, import and delete bumps the version: the key is no longer the unreadable file
            return version;
        }

        private bool IsCurrentVersionLocked(string key, long version) =>
            (!_keyVersions.TryGetValue(key, out long current) && version == 0) || current == version;

        /// <summary>
        /// DI-friendly parameterless constructor. Nexus DI requires a parameterless ctor
        /// (or an [Inject]/[Construct]-decorated one) to construct a type — the sole
        /// optional-string ctor made strict injection fail on the unresolved 'System.String'
        /// parameter ('{type} is not registered'), which broke every container that bound
        /// this service. Equivalent to the default salt.
        /// </summary>
        public EncryptedStorageService() : this("Nexus_Secure_Salt_2026") { }

        public EncryptedStorageService(string customSalt) : this(customSalt, StorageKeyBinding.Device) { }

        /// <param name="binding"><see cref="StorageKeyBinding.App"/> keeps data readable after a backup is
        /// restored on another phone; <see cref="StorageKeyBinding.Device"/> (the default) does not.</param>
        public EncryptedStorageService(string customSalt, StorageKeyBinding binding)
            : this(customSalt, binding, SystemInfo.deviceUniqueIdentifier) { }

        // deviceId is a parameter so tests can stand in for another phone.
        internal EncryptedStorageService(string customSalt, StorageKeyBinding binding, string deviceId)
        {
            if (string.IsNullOrEmpty(customSalt))
                customSalt = "Nexus_Secure_Salt_2026";

            using var sha256 = SHA256.Create();
            // Device-bound key for seed obfuscation
            byte[] deviceBoundKey = sha256.ComputeHash(Encoding.UTF8.GetBytes($"{deviceId ?? "Default_Device_ID"}_{customSalt}_{Application.identifier}"));

            string seedKey = "NT_StorageSeed";
            if (customSalt != "Nexus_Secure_Salt_2026")
                seedKey = $"NT_StorageSeed_{customSalt}";

            _storageFolderPath = customSalt == "Nexus_Secure_Salt_2026"
                ? Path.Combine(Application.persistentDataPath, "SecureData")
                : Path.Combine(Application.persistentDataPath, $"SecureData_{customSalt}");

            const string missing = "is missing from PlayerPrefs (PlayerPrefs.DeleteAll, or PlayerPrefs reset without the save files)";
            byte[] seedBytes;
            string appSeedKey = seedKey + "_App";
            if (binding == StorageKeyBinding.App)
            {
                byte[] appBoundKey = sha256.ComputeHash(Encoding.UTF8.GetBytes($"app_{customSalt}_{Application.identifier}"));
                if (HasSeed(appSeedKey))
                {
                    seedBytes = ReadOrRegenerateSeed(appSeedKey, appBoundKey, _storageFolderPath, out _seedReplaced);
                }
                else
                {
                    // Take over the device-bound seed (same keys, so existing files stay readable), or start one.
                    if (HasSeed(seedKey))
                    {
                        seedBytes = ReadOrRegenerateSeed(seedKey, deviceBoundKey, _storageFolderPath, out _seedReplaced);
                    }
                    else
                    {
                        seedBytes = NewSeed();
                        _seedReplaced = ReportNewSeed(appSeedKey, missing, _storageFolderPath, corrupt: false);
                    }
                    StoreSeed(appSeedKey, seedBytes, appBoundKey);
                }
            }
            else if (!HasSeed(seedKey))
            {
                seedBytes = NewSeed();
                StoreSeed(seedKey, seedBytes, deviceBoundKey);
                _seedReplaced = ReportNewSeed(seedKey, HasSeed(appSeedKey)
                    ? "is missing from PlayerPrefs: the store ran with StorageKeyBinding.App, and Device binding does not take over the App seed"
                    : missing, _storageFolderPath, corrupt: false);
            }
            else
            {
                seedBytes = ReadOrRegenerateSeed(seedKey, deviceBoundKey, _storageFolderPath, out _seedReplaced);
            }

            // Derive actual encryption & HMAC keys from the secure random seed
            byte[] finalHash = sha256.ComputeHash(seedBytes);

            // AES-256 key: full 32-byte hash
            _encryptionKey = finalHash;

            // Independent HMAC key: SHA256(seed || "hmac")
            byte[] hmacSalt = Encoding.UTF8.GetBytes("hmac");
            byte[] hmacSeed = new byte[seedBytes.Length + hmacSalt.Length];
            Buffer.BlockCopy(seedBytes, 0, hmacSeed, 0, seedBytes.Length);
            Buffer.BlockCopy(hmacSalt, 0, hmacSeed, seedBytes.Length, hmacSalt.Length);
            _hmacKey = sha256.ComputeHash(hmacSeed);

            // Legacy AES-128 key split kept for reading pre-migration save files;
            // successfully decrypted legacy payloads are re-encrypted with AES-256 (v2 format).
            _legacyEncryptionKey = new byte[16];
            _legacyHmacKey = new byte[16];
            Array.Copy(finalHash, 0, _legacyEncryptionKey, 0, 16);
            Array.Copy(finalHash, 16, _legacyHmacKey, 0, 16);

            if (!Directory.Exists(_storageFolderPath))
                Directory.CreateDirectory(_storageFolderPath);

            HookAppEvents();
        }

        private static byte[] NewSeed()
        {
            // A cryptographically secure random seed.
            var seed = new byte[32];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(seed);
            return seed;
        }

        private static byte[] Xor(byte[] bytes, byte[] key)
        {
            var result = new byte[32];
            for (int i = 0; i < 32; i++)
                result[i] = (byte)(bytes[i] ^ key[i % key.Length]);
            return result;
        }

        private static void StoreSeed(string prefsKey, byte[] seed, byte[] obfuscationKey)
        {
            PlayerPrefs.SetString(prefsKey, Convert.ToBase64String(Xor(seed, obfuscationKey)));
            PlayerPrefs.Save();
        }

        private static bool HasSeed(string prefsKey) => !string.IsNullOrEmpty(PlayerPrefs.GetString(prefsKey, null));

        private static byte[] ReadOrRegenerateSeed(string prefsKey, byte[] obfuscationKey, string folder, out bool savesLost)
        {
            savesLost = false;
            try
            {
                return Xor(Convert.FromBase64String(PlayerPrefs.GetString(prefsKey, null)), obfuscationKey);
            }
            catch (Exception ex)
            {
                var seed = NewSeed();
                StoreSeed(prefsKey, seed, obfuscationKey);
                savesLost = ReportNewSeed(prefsKey, $"could not be decoded ({ex.Message})", folder, corrupt: true);
                return seed;
            }
        }

        /// <summary>
        /// A new seed is a first run only while no save files exist: files on disk were written under the seed that is gone
        /// and cannot be read again, which is an error in every build (issue #166). Returns true when save files existed.
        /// </summary>
        private static bool ReportNewSeed(string prefsKey, string cause, string folder, bool corrupt)
        {
            int saves = 0;
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder))
                    if (file.EndsWith(".dat", StringComparison.Ordinal) || file.EndsWith(".dat.bak", StringComparison.Ordinal)) saves++;
            if (saves > 0)
            {
                NexusRuntime.Logger?.LogError(
                    $"[EncryptedStorageService] The storage seed '{prefsKey}' {cause}, and the {saves} save file(s) in '{folder}' were written under it: " +
                    "they cannot be read, and each of their keys reads as its default until it is written again. A new seed was created.");
                return true;
            }
            if (corrupt) NexusLog.WarnAlways($"[EncryptedStorageService] The storage seed '{prefsKey}' {cause}; no save file existed, so a new seed was created.");
            return false;
        }

        // Instance method-group handlers on the STATIC Application.focusChanged /
        // Application.quitting events rooted every undisposed instance (cache, encryption keys,
        // file-path cache) for the whole process lifetime — with domain reload disabled, each
        // context lifetime leaked one dead service. The application events are hooked exactly
        // ONCE with static forwarders. They used to route to the last instance constructed only,
        // so of two live stores (an App-bound and a Device-bound one, as the README shows) the
        // first never saved on focus loss or quit (issue #166). They now route to every live
        // instance, held by weak references so the static list still roots none; Dispose removes it.
        private static readonly object s_appEventsLock = new();
        private static readonly List<WeakReference<EncryptedStorageService>> s_liveInstances = new();
        private static bool s_appEventsHooked;

        private void HookAppEvents()
        {
            lock (s_appEventsLock)
            {
                s_liveInstances.RemoveAll(r => !r.TryGetTarget(out var s) || s._disposed);
                foreach (var reference in s_liveInstances)
                {
                    if (reference.TryGetTarget(out var other) && string.Equals(other._storageFolderPath, _storageFolderPath, StringComparison.Ordinal))
                        NexusLog.WarnAlways(
                            $"[EncryptedStorageService] Another live store already uses '{_storageFolderPath}': two caches over the same files " +
                            "overwrite each other's saves. Dispose the first one, or give the second its own salt.");
                }
                s_liveInstances.Add(new WeakReference<EncryptedStorageService>(this));
                if (!s_appEventsHooked)
                {
                    Application.focusChanged += StaticOnFocusChanged;
                    Application.quitting += StaticOnQuitting;
                    s_appEventsHooked = true;
                }
            }
        }

        private static List<EncryptedStorageService> LiveInstances()
        {
            var live = new List<EncryptedStorageService>();
            lock (s_appEventsLock)
            {
                foreach (var reference in s_liveInstances)
                    if (reference.TryGetTarget(out var instance) && !instance._disposed) live.Add(instance);
            }
            return live;
        }

        private static void StaticOnFocusChanged(bool hasFocus)
        {
            foreach (var instance in LiveInstances()) instance.OnFocusChanged(hasFocus);
        }

        private static void StaticOnQuitting()
        {
            foreach (var instance in LiveInstances())
            {
                // One store that throws must not cost the others their quit save.
                try { instance.OnQuitting(); }
                catch (Exception ex) { NexusRuntime.Logger?.LogError($"[EncryptedStorageService] Save on quit failed for '{instance._storageFolderPath}': {ex.Message}"); }
            }
        }

        // Android may freeze the process as soon as OnApplicationPause returns and rarely sends a quit, so a pause saves every
        // live store on the main thread before that call returns, whether or not the game has a Root (issue #203). Unity has no
        // static pause event: StoragePauseSaver, created before the first scene loads, calls this.
        internal static void StaticOnPause()
        {
            foreach (var instance in LiveInstances())
            {
                // One store that throws must not cost the others their pause save.
                try { instance.Save(); }
                catch (Exception ex) { NexusRuntime.Logger?.LogError($"[EncryptedStorageService] Save on pause failed for '{instance._storageFolderPath}': {ex.Message}"); }
            }
        }

        private void OnFocusChanged(bool hasFocus)
        {
            if (!hasFocus)
            {
                if (_disposed) return;
                // The focus-loss save (a desktop window losing focus, a system dialog) runs on a worker thread so the main
                // thread never waits for the disk; a phone going to the background also pauses, and the pause saves on the main
                // thread before it returns (StaticOnPause, issue #203). A failed background save is warned below; one the OS cut
                // short leaves the previous file in .bak, which the next read falls back to and reports (issue #166).
                // Capture logger on main thread before switching to background.
                var logger = NexusRuntime.Logger;
                // Use Task.Run for true background I/O so the Unity main thread is never
                // blocked waiting for disk writes during focus loss.
                // NOTE: the lambda intentionally captures `this` (via self) so the service
                // cannot be garbage-collected while background I/O is in flight — its
                // lifetime is tied to the owning context singleton anyway, but the explicit
                // capture makes the retention intentional and self-documenting.
                var self = this; // explicit capture for clarity
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { self.Save(); }
                    catch (Exception ex)
                    {
                        NexusLog.WarnAlways(logger, $"[EncryptedStorage] Background save on focus loss failed: {ex.Message}");
                    }
                });
            }
        }

        private void OnQuitting() => Save();

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed || _disposing) return;
                // Block new mutations while the final flush is in progress.  The old
                // check-Save-set sequence allowed SetString to add a dirty key after the
                // final Save and before _disposed became true.
                _disposing = true;
            }

            try
            {
                // Flush BEFORE the disposed flag is set: Save() returns early when _disposed,
                // so the previous order (flag first, Save() last) made the final dispose-time
                // save a silent no-op — dirty keys were lost on every context teardown.
                Save();
            }
            finally
            {
                string[] unsaved;
                lock (_lock)
                {
                    unsaved = new string[_dirtyKeys.Count];
                    _dirtyKeys.CopyTo(unsaved);
                    _disposed = true;
                    _disposing = false;
                }
                lock (_encodeLock)
                {
                    _writeAes?.Dispose();
                    _writeHmac?.Dispose();
                    _writeRandom?.Dispose();
                    _writeAes = null;
                    _writeHmac = null;
                    _writeRandom = null;
                    _encodedKeyNames.Clear();
                }
                // The final save is the last chance to write them: dropping them without a word lost a player's data (issue #166).
                if (unsaved.Length > 0)
                    NexusRuntime.Logger?.LogError(
                        $"[EncryptedStorageService] Disposed with {unsaved.Length} key(s) its final save could not write or delete, so their last changes are lost: " +
                        $"'{string.Join("', '", unsaved)}' in '{_storageFolderPath}'. The warnings before this line say why each one failed.");
            }
            // Detach the instance from the static forwarders. The static hook
            // itself intentionally stays (one delegate, retains no instance) — per-instance
            // subscribe/unsubscribe on the static events was the leak.
            lock (s_appEventsLock)
            {
                s_liveInstances.RemoveAll(r => !r.TryGetTarget(out var s) || ReferenceEquals(s, this));
            }
        }

        public int GetInt(string key, int defaultValue = 0)
        {
            string valStr = GetString(key, null);
            return valStr != null && IntegerStorageCodec.TryDecode(valStr, out long res) && res >= int.MinValue && res <= int.MaxValue ? (int)res : defaultValue;
        }

        public void SetInt(string key, int value) => SetString(key, IntegerStorageCodec.Encode(value));

        public bool GetBool(string key, bool defaultValue = false)
        {
            string valStr = GetString(key, null);
            return valStr != null && bool.TryParse(valStr, out bool res) ? res : defaultValue;
        }

        public void SetBool(string key, bool value) => SetString(key, value.ToString());

        public float GetFloat(string key, float defaultValue = 0f)
        {
            string valStr = GetString(key, null);
            return valStr != null && float.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float res) ? res : defaultValue;
        }

        public void SetFloat(string key, float value) => SetString(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public long GetLong(string key, long defaultValue = 0L)
        {
            string valStr = GetString(key, null);
            return valStr != null && IntegerStorageCodec.TryDecode(valStr, out long res) ? res : defaultValue;
        }

        public void SetLong(string key, long value) => SetString(key, IntegerStorageCodec.Encode(value));

        public BigDouble GetBigDouble(string key, BigDouble defaultValue = default)
        {
            return BigDoubleStorageCodec.Decode(GetString(key, null), defaultValue);
        }

        public void SetBigDouble(string key, BigDouble value)
        {
            SetString(key, BigDoubleStorageCodec.Encode(value));
        }

        public string GetString(string key, string defaultValue = "")
        {
            if (_disposed)
            {
                ReportUseAfterDispose("GetString", key, "returns the default, not the saved value");
                return defaultValue;
            }
            return Read(key, out string value) == StorageReadStatus.Present ? value : defaultValue;
        }

        /// <summary>
        /// Reads a value and says which case it is (issue #147): <see cref="StorageReadStatus.Present"/>,
        /// <see cref="StorageReadStatus.Absent"/> (never written, or deleted) or <see cref="StorageReadStatus.Unreadable"/>: the
        /// file is there but fails its check (tampered, written under another seed or on another phone), is damaged, or could
        /// not be read this time; a warning in every build says which. A key stays Unreadable until it is written, imported or
        /// deleted, and <see cref="HasKey"/> answers true for it.
        /// </summary>
        public StorageReadStatus TryGetString(string key, out string value)
        {
            if (_disposed)
            {
                ReportUseAfterDispose("TryGetString", key, "reports Unreadable, not the saved value");
                value = null;
                return StorageReadStatus.Unreadable;
            }
            return Read(key, out value);
        }

        private StorageReadStatus CachedLocked(string key, string cached, out string value)
        {
            value = cached;
            if (cached != null) return StorageReadStatus.Present;
            return _unreadable.Contains(key) ? StorageReadStatus.Unreadable : StorageReadStatus.Absent;
        }

        /// <summary>
        /// Reads a value. B1: the slow parts (file existence check, read, decrypt)
        /// run OUTSIDE the shared lock — a slow first read cannot stall every other
        /// key operation. Only the small cache/dirty-set updates take the lock.
        /// </summary>
        private StorageReadStatus Read(string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(key)) return StorageReadStatus.Absent;

            string filePath, mainPath;
            long readVersion;
            lock (_lock)
            {
                if (_cache.TryGetValue(key, out string cachedVal))
                    return CachedLocked(key, cachedVal, out value);

                _keyVersions.TryGetValue(key, out readVersion);
            }

            // ── Slow path, outside the lock ──
            // The path lookup (file attributes, the legacy MD5 name) runs here too (#314 R3-11): writers serialize on
            // _writeLock, not _lock, so _lock never kept the files still, and a write after readVersion fails the version
            // check below, which keeps the cache from taking a stale value.
            try
            {
                filePath = ResolveExistingFilePath(key);
                mainPath = GetFilePath(key);
                if (filePath == null)
                    return CacheNegativeResult(key, readVersion, out value);

                string backupPath = mainPath + ".bak";
                string problem = Decode(File.ReadAllBytes(filePath), key, out string val, out bool olderFormat, out bool unversioned);
                // File.Replace keeps the previous version in .bak: a main file emptied by a power loss, or one that fails
                // its check, falls back to it, and so does a main file an interrupted two-rename commit never put back (#166)
                bool fromBackup = filePath == backupPath;
                if (problem != null && filePath == mainPath && FileExistsForRead(backupPath)
                    && Decode(File.ReadAllBytes(backupPath), key, out string backupValue, out olderFormat, out unversioned) == null)
                {
                    NexusLog.WarnAlways($"[EncryptedStorage] The save file for key '{key}' {problem}: read the version before its last write from the backup, so that write is lost, and writes it back.");
                    val = backupValue;
                    fromBackup = true;
                    problem = null;
                }
                else if (fromBackup && problem == null)
                {
                    NexusLog.WarnAlways($"[EncryptedStorage] The save file for key '{key}' is missing and its backup is not (an interrupted save): read the version before the last write from the backup and writes it back.");
                }

                if (problem != null)
                {
                    if (problem == IntegrityFailure) LogTamperWarning(key);
                    else NexusLog.WarnAlways($"[EncryptedStorage] The save file for key '{key}' {problem}: unreadable, reverting to default.");
                    return CacheNegativeResult(key, readVersion, out value, unreadable: true);
                }

                // A recovered, v2 or unversioned value is re-encrypted as v3 under the current (FNV-1a) name; an unversioned
                // file's legacy MD5-named copy is then dropped (A6). B1 invariant: SaveKeyToDisk performs blocking file I/O
                // (encrypt + atomic stage/rename under _writeLock), so it must NOT run under the shared _lock. A concurrent
                // SetString during the rewrite leaves the key dirty, so the next Save() writes the fresher cached value over
                // this file; the TOCTOU guard below keeps the cache authoritative in the meantime.
                if (fromBackup || olderFormat || unversioned)
                    MigrateKeyIfCurrent(key, val, readVersion, unversioned);

                lock (_lock)
                {
                    // A SetString/DeleteKey completed while disk I/O was in flight.  The
                    // cache is authoritative; never overwrite its newer value with stale
                    // bytes read before that mutation.
                    if (!IsCurrentVersionLocked(key, readVersion))
                    {
                        return _cache.TryGetValue(key, out string currentValue)
                            ? CachedLocked(key, currentValue, out value)
                            : StorageReadStatus.Absent;
                    }
                    // Guard against TOCTOU race: if SetString was called concurrently while reading from disk,
                    // keep the fresher dirty cache value instead of overwriting with disk bytes.
                    if (_dirtyKeys.Contains(key) && _cache.TryGetValue(key, out string currentVal) && currentVal != null)
                    {
                        value = currentVal;
                        return StorageReadStatus.Present;
                    }
                    _cache[key] = val;
                }
                value = val;
                return StorageReadStatus.Present;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Transient (file locked by another process, disk busy): not cached, the next read retries the disk.
                NexusLog.WarnAlways($"[EncryptedStorage] Could not read save key '{key}' this time: {ex.Message}");
                return StorageReadStatus.Unreadable;
            }
            catch (Exception ex)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Failed to read/decrypt save key '{key}': {ex.Message}");
                return CacheNegativeResult(key, readVersion, out value, unreadable: true);
            }
        }

        /// <summary>
        /// Caches a negative (missing/corrupt) result only for the generation read.
        /// A completed delete is authoritative too, even though its cache value is null and no longer dirty.
        /// </summary>
        private StorageReadStatus CacheNegativeResult(string key, long readVersion, out string value, bool unreadable = false)
        {
            lock (_lock)
            {
                value = null;
                if (!IsCurrentVersionLocked(key, readVersion) || _dirtyKeys.Contains(key)
                    || (_cache.TryGetValue(key, out var existing) && existing != null))
                {
                    return _cache.TryGetValue(key, out var current)
                        ? CachedLocked(key, current, out value)
                        : StorageReadStatus.Absent;
                }
                _cache[key] = null;
                if (unreadable) _unreadable.Add(key);
                return CachedLocked(key, null, out value);
            }
        }

        private const string IntegrityFailure = "fails its integrity check";

        /// <summary>
        /// Decodes a save file of any format. Returns null when it decoded, else what is wrong with it.
        /// <paramref name="olderFormat"/>: a v2 file; <paramref name="unversioned"/>: a file with no version byte.
        /// </summary>
        private string Decode(byte[] rawData, string key, out string value, out bool olderFormat, out bool unversioned)
        {
            value = null;
            olderFormat = unversioned = false;
            if (rawData.Length < LegacyHeaderSize) return $"is {rawData.Length} bytes, shorter than any save";

            // Version 2/3: 1 (version) + 16 (IV) + 32 (HMAC) = 49 bytes minimum header; an unversioned file: 16 (IV) + 16 (HMAC).
            bool looksVersioned = rawData.Length >= HeaderSize
                && (rawData[0] == CurrentFormatVersion || rawData[0] == LegacyV2FormatVersion);
            if (looksVersioned && TryReadCurrentFormat(rawData, key, out value))
            {
                olderFormat = rawData[0] == LegacyV2FormatVersion;
                return null;
            }
            // Also when it looked versioned: an unversioned file's first IV byte can be 2 or 3 (issue #166).
            if (TryReadLegacy(rawData, out value))
            {
                unversioned = true;
                return null;
            }
            return IntegrityFailure;
        }

        private void MigrateKeyIfCurrent(string key, string value, long readVersion, bool deleteLegacy)
        {
            lock (_writeLock)
            {
                lock (_lock)
                {
                    if (_disposed || _disposing || !IsCurrentVersionLocked(key, readVersion)) return;
                }
                bool saved = SaveKeyToDisk(key, value);
                if (saved && deleteLegacy) TryDeleteLegacyFile(key);
                if (!saved)
                {
                    lock (_lock)
                    {
                        if (!_disposed && !_disposing && IsCurrentVersionLocked(key, readVersion))
                        {
                            _cache[key] = value;
                            _dirtyKeys.Add(key);
                        }
                    }
                }
            }
        }

        private void LogTamperWarning(string key)
        {
            if (_seedReplaced)
                NexusLog.WarnAlways($"[EncryptedStorage] The save file for key '{key}' was written under the storage seed this run replaced (see the error at start): reverting to default.");
            else
                NexusLog.WarnAlways($"[EncryptedStorage] Save file tampering detected for key: {key}! Reverting to default.");
        }

        /// <summary>
        /// Decodes a version-2 or version-3 payload: VERSION(1) + IV(16) + HMAC(32) + cipherText.
        /// Version 3 HMACs (IV || ciphertext || keyName) so a valid file replayed under a
        /// different key name fails verification; version 2 (pre key-binding) HMACs
        /// (IV || ciphertext) and is accepted read-only for migration. The caller knows
        /// the key, so the key name is passed in for v3 verification. Pure: performs no
        /// cache or file writes (the caller owns those).
        /// </summary>
        private bool TryReadCurrentFormat(byte[] rawData, string key, out string value)
        {
            value = null;
            byte version = rawData[0];
            if (version != CurrentFormatVersion && version != LegacyV2FormatVersion)
                return false;

            const int ivOffset = 1;
            const int hmacOffset = 17; // 1 + 16
            const int cipherOffset = 49; // 1 + 16 + 32

            byte[] iv = new byte[16];
            byte[] hmac = new byte[32];
            byte[] cipherText = new byte[rawData.Length - cipherOffset];

            Buffer.BlockCopy(rawData, ivOffset, iv, 0, 16);
            Buffer.BlockCopy(rawData, hmacOffset, hmac, 0, 32);
            Buffer.BlockCopy(rawData, cipherOffset, cipherText, 0, cipherText.Length);

            // Verify HMAC-SHA256 (full 32 bytes). v3 binds the key name; v2 does not.
            byte[] computedHmac = version == CurrentFormatVersion
                ? ComputeHmac(cipherText, iv, key)
                : ComputeHmacWithKey(cipherText, iv, _hmacKey);
            if (!CompareHashes(hmac, computedHmac))
                return false;

            // Decrypt payload with AES-256
            using var aes = Aes.Create();
            aes.Key = _encryptionKey;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            byte[] plainBytes = decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
            value = Encoding.UTF8.GetString(plainBytes);
            return true;
        }

        /// <summary>
        /// Decodes an unversioned (v1) payload: IV(16) + the first 16 bytes of HMAC-SHA256(IV || cipherText) + cipherText.
        /// Builds from 2026-07-18 to 2026-07-31 wrote AES-256 with the current keys, builds from 2026-07-10 the AES-128
        /// split of the same seed; both are tried. Since 54a9393 the stored 16 bytes were compared with the whole 32-byte
        /// HMAC, which never matches, so every such file read as tampered (issue #166). Files from before the storage seed
        /// (2026-07-05 to 2026-07-10) used other keys and are not read. Pure: performs no cache or file writes.
        /// </summary>
        private bool TryReadLegacy(byte[] rawData, out string value)
            => TryReadUnversioned(rawData, _encryptionKey, _hmacKey, out value)
               || TryReadUnversioned(rawData, _legacyEncryptionKey, _legacyHmacKey, out value);

        private static bool TryReadUnversioned(byte[] rawData, byte[] encryptionKey, byte[] hmacKey, out string value)
        {
            value = null;
            try
            {
                byte[] iv = new byte[16];
                byte[] hmac = new byte[16];
                byte[] cipherText = new byte[rawData.Length - 32];

                Buffer.BlockCopy(rawData, 0, iv, 0, 16);
                Buffer.BlockCopy(rawData, 16, hmac, 0, 16);
                Buffer.BlockCopy(rawData, 32, cipherText, 0, cipherText.Length);

                if (!CompareHashes(hmac, ComputeHmacWithKey(cipherText, iv, hmacKey), 16)) return false;

                using var aes = Aes.Create();
                aes.Key = encryptionKey;
                aes.IV = iv;
                using var decryptor = aes.CreateDecryptor();
                byte[] plainBytes = decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
                value = Encoding.UTF8.GetString(plainBytes);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Legacy decode failed: {ex.Message}");
                return false;
            }
        }

        public void SetString(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;

            bool autoSave;
            long version;
            lock (_lock)
            {
                if (_disposed || _disposing) goto disposed;
                // Only skip when the cache actually holds the same value: an unread key
                // must not swallow SetString(key, null) (the tombstone still has to
                // propagate to Save() so the on-disk file is deleted). An unreadable key is cached as null too,
                // but its file is still there: the null write must delete it (issue #324).
                if (_cache.TryGetValue(key, out string oldVal) && oldVal == value
                    && !(value == null && _unreadable.Contains(key))) return;

                _cache[key] = value;
                version = BumpKeyVersionLocked(key);
                // Every mutation is dirty until its exact version reaches disk.  AutoSave
                // removes this marker only after a successful conditional write; this also
                // lets a concurrent Dispose final-flush an AutoSave call already in flight.
                _dirtyKeys.Add(key);

                if (!AutoSave)
                {
                    return;
                }
                autoSave = true;
            }

            // I/O outside lock: AutoSave writes each value immediately. A null value is a
            // tombstone: the on-disk file is deleted (matching Save()'s contract).
            bool writeSucceeded = false;
            if (autoSave)
            {
                lock (_writeLock)
                {
                    bool shouldWrite;
                    lock (_lock)
                    {
                        // A newer mutation owns the next write.  Skipping this stale write
                        // prevents an older AutoSave from overwriting the newer disk value.
                        shouldWrite = !_disposed && !_disposing && IsCurrentVersionLocked(key, version);
                    }
                    if (shouldWrite)
                        writeSucceeded = value == null
                            ? DeleteKeyFilesFromDisk(key)
                            : SaveKeyToDisk(key, value);
                }
            }

            if (autoSave && !writeSucceeded)
            {
                // A failed (or superseded) AutoSave write must never be silently dropped.
                // Preserve dirtiness only when this operation is still the current version;
                // a newer mutation will own its own retry/write path.
                lock (_lock)
                {
                    if (!_disposed && !_disposing && IsCurrentVersionLocked(key, version))
                        _dirtyKeys.Add(key);
                }
            }
            else if (autoSave)
            {
                lock (_lock)
                {
                    if (IsCurrentVersionLocked(key, version))
                        _dirtyKeys.Remove(key);
                }
            }
            return;

        disposed: // reported outside _lock
            ReportUseAfterDispose("SetString", key, "the value is not stored");
        }

        /// <summary>
        /// Writes a current-format (v3, key name bound into the HMAC) file: VERSION(1) + IV(16) + HMAC-SHA256(32) + cipherText.
        /// Returns true on success, false on failure (caller retains the dirty key for retry).
        /// The write is ATOMIC — the payload is staged to a temp file and then
        /// rename/overwrite-moved into place in a single filesystem operation. A crash
        /// can only ever leave the previous good file or the new complete file, never
        /// a deleted-but-not-replaced hole.
        /// </summary>
        private bool SaveKeyToDisk(string key, string value)
        {
            string filePath = GetFilePath(key);
            byte[] finalBuffer = null;
            try
            {
                finalBuffer = EncodeCurrentFormat(key, value, out int length);

                // Atomic write: stage to temp, then overwrite-rename (single operation on
                // the same volume). Never Delete-then-Move — the pre-fix data-loss window.
                // File.Replace (netstandard 2.0+) is atomic on Windows (MoveFileEx
                // REPLACE_EXISTING) and Unix (rename). The File.Move(src, dst, overwrite)
                // overload used before is .NET Core 3.0+ only and does not exist in
                // Unity's .NET Standard 2.1 reference profile.
                WriteRawDataAtomically(filePath, finalBuffer, length);
                return true;
            }
            catch (Exception ex)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Save write failed for key '{key}': {ex.Message}");
                return false;
            }
            finally { if (finalBuffer != null) ArrayPool<byte>.Shared.Return(finalBuffer, clearArray: true); }
        }

        // Caller owns the rental and returns it after write/export, even on failure.
        private byte[] EncodeCurrentFormat(string key, string value, out int length)
        {
            lock (_encodeLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(EncryptedStorageService));
                _writeAes ??= Aes.Create();
                _writeHmac ??= new HMACSHA256(_hmacKey);
                _writeRandom ??= RandomNumberGenerator.Create();
                value ??= string.Empty;
                int count = Encoding.UTF8.GetByteCount(value);
                byte[] plain = ArrayPool<byte>.Shared.Rent(Math.Max(1, count));
                try
                {
                    Encoding.UTF8.GetBytes(value, 0, value.Length, plain, 0);
                    _writeRandom.GetBytes(_writeIV); // never reuse an IV when reusing the algorithm
                    using var encryptor = _writeAes.CreateEncryptor(_encryptionKey, _writeIV);
                    byte[] cipher = encryptor.TransformFinalBlock(plain, 0, count);
                    if (!_encodedKeyNames.TryGetValue(key, out byte[] keyBytes))
                        _encodedKeyNames[key] = keyBytes = Encoding.UTF8.GetBytes(key);
                    _writeHmac.Initialize();
                    _writeHmac.TransformBlock(_writeIV, 0, _writeIV.Length, null, 0);
                    _writeHmac.TransformBlock(keyBytes, 0, keyBytes.Length, null, 0);
                    _writeHmac.TransformBlock(cipher, 0, cipher.Length, null, 0);
                    // TransformFinalBlock returns a COPY of its input; finalize empty
                    // rather than duplicating the entire ciphertext solely for the HMAC.
                    _writeHmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] hmac = _writeHmac.Hash;
                    length = HeaderSize + cipher.Length;
                    byte[] result = ArrayPool<byte>.Shared.Rent(length);
                    result[0] = CurrentFormatVersion;
                    Buffer.BlockCopy(_writeIV, 0, result, 1, 16);
                    Buffer.BlockCopy(hmac, 0, result, 17, 32);
                    Buffer.BlockCopy(cipher, 0, result, HeaderSize, cipher.Length);
                    return result;
                }
                finally { ArrayPool<byte>.Shared.Return(plain, clearArray: true); }
            }
        }

        public string ExportEncryptedSaveData(string key) => ExportEncryptedSaveData(key, out _);

        /// <summary>
        /// The key's value as a Base64 payload that <see cref="ImportEncryptedSaveData(string, string)"/> accepts under the
        /// same storage seed. It is the value the store reads, an unsaved write included. Null when there is nothing to
        /// export: <paramref name="failure"/> then says why, and a failure (not a key that has no value) is also warned in
        /// every build.
        /// </summary>
        public string ExportEncryptedSaveData(string key, out string failure)
        {
            if (string.IsNullOrEmpty(key)) return ExportFailed(key, "the key is empty", out failure);
            if (_disposed) return ExportFailed(key, "the store is disposed", out failure);
            // The export read the save file: after a failed save it held an older value, and a key kept only in .bak or under
            // its older (MD5) file name exported as null (issue #166). It now encodes what the store reads.
            var status = Read(key, out string value);
            if (status != StorageReadStatus.Present)
            {
                if (status == StorageReadStatus.Unreadable)
                    return ExportFailed(key, "its save file could not be read (the warning before this line says why)", out failure);
                failure = "the key has no value";
                return null;
            }
            try
            {
                byte[] encoded = EncodeCurrentFormat(key, value, out int length);
                try
                {
                    string payload = Convert.ToBase64String(encoded, 0, length);
                    failure = null;
                    return payload;
                }
                finally { ArrayPool<byte>.Shared.Return(encoded, clearArray: true); }
            }
            catch (Exception ex)
            {
                return ExportFailed(key, $"it could not be encrypted: {ex.Message}", out failure);
            }
        }

        private static string ExportFailed(string key, string reason, out string failure)
        {
            failure = reason;
            NexusLog.WarnAlways($"[EncryptedStorage] Export of key '{key}' failed: {reason}.");
            return null;
        }

        public event Action<string> KeyImported;

        public bool ImportEncryptedSaveData(string key, string base64Data) => ImportEncryptedSaveData(key, base64Data, out _);

        /// <summary>
        /// Replaces the key's save with a payload from <see cref="ExportEncryptedSaveData(string)"/>. False when it is
        /// refused: <paramref name="failure"/> then says why, and every refusal is also warned in every build. The local
        /// save is untouched by a refused import.
        /// </summary>
        public bool ImportEncryptedSaveData(string key, string base64Data, out string failure)
        {
            // Each of these refusals returned false with no reason and no log in any build (issue #166).
            if (string.IsNullOrEmpty(key)) return ImportRefused(key, "the key is empty", out failure);
            if (string.IsNullOrEmpty(base64Data))
            {
                // Nothing to import (no cloud copy yet), like an export of a key that has no value: the reason, no line.
                failure = "the data is empty";
                return false;
            }
            string refused = null;
            bool gateTaken = false;
            long serial = 0;
            try
            {
                byte[] rawData;
                try { rawData = Convert.FromBase64String(base64Data); }
                catch (FormatException) { return ImportRefused(key, "the data is not Base64", out failure); }
                // Accept v2 (migrates to v3 on the next read) and v3; anything else is rejected.
                if (rawData.Length < HeaderSize)
                    return ImportRefused(key, $"the data is {rawData.Length} bytes, shorter than any save", out failure);
                if (rawData[0] != CurrentFormatVersion && rawData[0] != LegacyV2FormatVersion)
                    return ImportRefused(key, $"the data has format version {rawData[0]}, and this build imports {LegacyV2FormatVersion} and {CurrentFormatVersion}", out failure);

                // Validate before replacing the local file so a corrupt cloud backup cannot
                // destroy a valid save already stored on the device.
                if (!TryReadCurrentFormat(rawData, key, out string value))
                    return ImportRefused(key, "the data fails its integrity check: it was exported for another key or under another storage seed " +
                        "(StorageKeyBinding.Device on another phone, another salt, or a seed replaced since), or it was changed", out failure);

                // Held to the end of the commit, released before the notification: a writer inside HoldImports waits (#505).
                System.Threading.Monitor.Enter(_importGate, ref gateTaken);
                string path;
                long version;
                lock (_lock)
                {
                    if (_disposed || _disposing) refused = "the store is disposed";
                    path = GetFilePath(key);
                    _keyVersions.TryGetValue(key, out version);
                }
                // A queued import cannot replace a newer accepted cache mutation.
                // Cache operations stay nonblocking while disk commits are serialized.
                if (refused == null)
                {
                    lock (_writeLock)
                    {
                        lock (_lock)
                        {
                            if (_disposed || _disposing) refused = "the store is disposed";
                            else if (!IsCurrentVersionLocked(key, version)) refused = "the key was written while the import waited, and that newer value is kept";
                        }
                        if (refused == null)
                        {
                            WriteRawDataAtomically(path, rawData);
                            AfterImportWriteForTest?.Invoke();
                            lock (_lock)
                            {
                                if (IsCurrentVersionLocked(key, version))
                                {
                                    _cache[key] = value;
                                    BumpKeyVersionLocked(key);
                                    _dirtyKeys.Remove(key);
                                    serial = ++_importSerial;
                                    if (!_unannouncedImports.TryGetValue(key, out List<long> pending)) _unannouncedImports[key] = pending = new List<long>();
                                    pending.Add(serial);
                                }
                                else refused = "the key was written while the import waited, and that newer value is kept";
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                refused = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally { if (gateTaken) System.Threading.Monitor.Exit(_importGate); }
            if (refused != null) return ImportRefused(key, refused, out failure);
            failure = null;
            RaiseKeyImported(key, serial);
            return true;
        }

        // Handlers run after every lock is released: a subscriber (the economy) takes its own lock and then reads this store. One
        // that throws is logged and does not fail an import that already wrote. A handler that subscribed while the raise was
        // running (the economy's first touch of the store, #517) is called too, before the import's entry is forgotten: the check
        // and the forgetting share one _lock hold, so a drain that took the key after subscribing is always followed by a call.
        private void RaiseKeyImported(string key, long serial)
        {
            var called = new List<Delegate>();
            try
            {
                while (true)
                {
                    List<Delegate> fresh = null;
                    lock (_lock)
                    {
                        var pending = new List<Delegate>(called);
                        Delegate[] current = KeyImported?.GetInvocationList() ?? Array.Empty<Delegate>();
                        foreach (Delegate d in current)
                            if (!pending.Remove(d)) (fresh ??= new List<Delegate>()).Add(d);
                        if (fresh == null)
                        {
                            ForgetImportLocked(key, serial);
                            return;
                        }
                    }
                    foreach (Delegate d in fresh)
                    {
                        called.Add(d);
                        try { ((Action<string>)d)(key); }
                        catch (Exception ex) { NexusLog.WarnAlways($"[EncryptedStorage] A KeyImported subscriber threw for key '{key}': {ex.GetType().Name}: {ex.Message}"); }
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    ForgetImportLocked(key, serial);
                }
            }
        }

        // Test seam (#455): runs after an import's file write, before its final version check, so a harness can land a newer write in that window.
        internal Action AfterImportWriteForTest;

        private static bool ImportRefused(string key, string reason, out string failure)
        {
            failure = reason;
            NexusLog.WarnAlways($"[EncryptedStorage] Import of key '{key}' refused: {reason}.");
            return false;
        }

        private void WriteRawDataAtomically(string filePath, byte[] rawData, int length = -1)
        {
            // The whole stage-to-temp + replace sequence is one critical section.
            // Without this, concurrent callers (AutoSave on a worker thread + Save() on
            // focus loss) both wrote the SAME "filePath.tmp" and raced the rename — a
            // torn file that HMAC verification then rejects on the next load. Serializing
            // under _writeLock restores atomicity for the shared temp-name scheme while
            // keeping the fast cache path (_lock) independent.
            lock (_writeLock)
            {
                if (!_writePaths.TryGetValue(filePath, out var paths))
                    _writePaths[filePath] = paths = (filePath + ".tmp", filePath + ".bak");
                string tempPath = paths.Temp;
                string backupPath = paths.Backup;
                // One complete payload is already buffered. Avoid File.WriteAllBytes'
                // extra stream buffer, and write only the used part of a pooled array.
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1))
                    stream.Write(rawData, 0, length < 0 ? rawData.Length : length);

                const int maxAttempts = 3;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(filePath))
                            ReplaceCurrentFile(tempPath, filePath, backupPath);
                        else
                            File.Move(tempPath, filePath);
                        break;
                    }
                    catch (IOException) when (attempt < maxAttempts - 1)
                    {
                        // Brief exponential back-off (1 ms, 2 ms). Deliberately synchronous:
                        // this is a sync PlayerPrefs-style API and Save() also runs on the
                        // sync quit path, so awaiting is not possible here.
                        System.Threading.Tasks.Task.Delay(1 << attempt).GetAwaiter().GetResult(); // NEXUS003-exempt: 1-2 ms sync IO backoff (sync API + quit path cannot await)
                    }
                    catch (Exception ex) when (ex is PlatformNotSupportedException or NotImplementedException)
                    {
                        // Platforms without replacement support use a recoverable
                        // two-rename commit. The previous complete file stays in .bak
                        // until the staged file reaches its final path. A diagnostic, not a failure: the save is
                        // kept, so it stays in development builds (#164).
                        NexusRuntime.Logger?.LogWarning(
                            "[EncryptedStorage] File.Replace not supported; preserving a recoverable backup during commit.");
                        // Preserve a complete previous save throughout the fallback. On
                        // restart ResolveExistingFilePath reads .bak if the final move
                        // never happened. Never delete the only committed copy.
                        if (File.Exists(backupPath)) File.Delete(backupPath);
                        if (File.Exists(filePath)) File.Move(filePath, backupPath);
                        File.Move(tempPath, filePath);
                        break;
                    }
                }
            }
        }

        public bool HasKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;

            lock (_lock)
            {
                if (_cache.TryGetValue(key, out string cachedVal))
                    return cachedVal != null || _unreadable.Contains(key); // an unreadable file is still there (issue #147)
            }

            // B1 invariant: file I/O outside the shared lock so slow disk access doesn't stall other operations
            // A key written by an older build may still live under its legacy
            // MD5-derived filename — report it as present so migration can run.
            try { return ResolveExistingFilePath(key) != null; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Could not query save key '{key}' this time: {ex.Message}");
                // An unavailable path is not confirmed absence. Do not invite callers to reset it.
                return true;
            }
        }

        /// <summary>Platform replace seam; unsupported implementations use backup recovery.</summary>
        protected virtual void ReplaceCurrentFile(string stagedPath, string currentPath, string backupPath)
            => File.Replace(stagedPath, currentPath, backupPath);

        public void DeleteKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return;

            long version;
            lock (_lock)
            {
                if (_disposed || _disposing) goto disposed;
                _cache[key] = null;
                // A delete waiting for the write lock is still uncommitted.
                _dirtyKeys.Add(key);
                version = BumpKeyVersionLocked(key);
            }

            // B1 invariant: file I/O outside _lock.  Serialize it with Save/AutoSave and
            // skip this delete if a newer mutation superseded it.
            lock (_writeLock)
            {
                bool shouldDelete;
                lock (_lock) shouldDelete = !_disposed && !_disposing && IsCurrentVersionLocked(key, version);
                if (shouldDelete)
                {
                    bool deleted = DeleteKeyFilesFromDisk(key);
                    lock (_lock)
                    {
                        if (!_disposed && !_disposing && IsCurrentVersionLocked(key, version))
                        {
                            if (deleted) _dirtyKeys.Remove(key);
                            else _dirtyKeys.Add(key);
                        }
                    }
                }
            }
            return;

        disposed: // reported outside _lock
            ReportUseAfterDispose("DeleteKey", key, "the key is not deleted");
        }

        // A call on a disposed store did nothing and said nothing (issue #166). Once per operation and key, so a loop does not flood the log.
        private void ReportUseAfterDispose(string operation, string key, string consequence)
        {
            lock (_lock)
            {
                if (!_reportedAfterDispose.Add(operation + "|" + key)) return;
            }
            NexusLog.WarnAlways(
                $"[EncryptedStorageService] {operation}('{key}') on the store for '{_storageFolderPath}' after Dispose: {consequence} " +
                "(first for this call and key; repeats are not logged).");
        }

        /// <summary>
        /// Deletes the on-disk file(s) for a key (current + legacy name). Returns false if
        /// any existing file could not be removed. Call OUTSIDE _lock (B1 invariant).
        /// </summary>
        private bool DeleteKeyFilesFromDisk(string key)
        {
            bool ok = true;
            string path = GetFilePath(key);
            string legacyPath = GetLegacyFilePath(key);

            foreach (var recoveryPath in new[] { path + ".bak", path + ".tmp" })
            {
                // File.Exists also returns false on access/I/O errors. Only the delete
                // can confirm removal; a genuinely missing file is already a no-op.
                try { File.Delete(recoveryPath); }
                catch (Exception ex)
                {
                    NexusLog.WarnAlways($"[EncryptedStorage] Recovery file delete failed for '{key}': {ex.Message}");
                    ok = false;
                }
            }

            try { File.Delete(path); }
            catch (Exception ex)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Delete failed for key '{key}': {ex.Message}");
                ok = false;
            }

            if (legacyPath != null)
            {
                try { File.Delete(legacyPath); }
                catch (Exception ex)
                {
                    NexusLog.WarnAlways($"[EncryptedStorage] Delete (legacy) failed for key '{key}': {ex.Message}");
                    ok = false;
                }
            }
            return ok;
        }

        public void Save() => SavePending(confirmationRequired: false);

        /// <summary>
        /// Confirms the filesystem commits of all pending writes/deletes at the final cache-lock check.
        /// Returns false on any failed write, concurrent mutation, or disposal. Keys commit individually,
        /// not as a multi-key transaction; exactly-once consumers keep state and receipt id in one blob.
        /// </summary>
        public bool TrySave() => SavePending(confirmationRequired: true);

        public bool CanConfirmKeys => true;

        /// <summary>
        /// Writes every pending change and answers false only when one of <paramref name="keys"/> failed to write or delete (issue #466):
        /// a key that fails for another reason stays pending for the next save without failing these. False during and after disposal.
        /// </summary>
        public bool TrySaveKeys(IReadOnlyCollection<string> keys)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            // while disposing SetString refuses values, so a key that is not pending was not necessarily written
            lock (_lock) { if (_disposed || _disposing) return false; }
            var failed = new HashSet<string>(StringComparer.Ordinal);
            SavePending(confirmationRequired: false, failed);
            lock (_lock) { if (_disposed || _disposing) return false; }
            foreach (var key in keys)
                if (failed.Contains(key)) return false;
            return true;
        }

        private bool SavePending(bool confirmationRequired, HashSet<string> failedKeys = null)
        {
            long mutationVersion;
            lock (_lock)
            {
                if (_disposed || (confirmationRequired && _disposing)) return false;
                mutationVersion = _mutationVersion;
            }
            lock (_writeLock)
            {
                string[] keysToWrite;
                lock (_lock)
                {
                    if (_disposed || (confirmationRequired && _disposing)) return false;
                    if (_dirtyKeys.Count == 0) return !_disposing && _mutationVersion == mutationVersion;
                    keysToWrite = new string[_dirtyKeys.Count];
                    _dirtyKeys.CopyTo(keysToWrite);
                }

                bool allSucceeded = true;
                foreach (var key in keysToWrite)
                {
                    string val;
                    bool isTombstone;
                    long version;
                    lock (_lock)
                    {
                        if (_disposed || !_cache.TryGetValue(key, out val))
                        {
                            allSucceeded = false;
                            failedKeys?.Add(key);
                            continue;
                        }
                        isTombstone = val == null;
                        // Value and version are read together under the lock; a SetString/DeleteKey
                        // that lands during the disk write below is caught by the version checks after it.
                        _keyVersions.TryGetValue(key, out version);
                    }

                    bool success;
                    if (isTombstone)
                    {
                        // SetString(key, null): the old file must be deleted, otherwise the
                        // stale on-disk value resurrects the key on the next session.
                        success = DeleteKeyFilesFromDisk(key);
                    }
                    else
                    {
                        success = SaveKeyToDisk(key, val);
                    }
                    if (!success)
                    {
                        allSucceeded = false;
                        failedKeys?.Add(key);
                        lock (_lock)
                        {
                            if (!_disposed && IsCurrentVersionLocked(key, version))
                                _dirtyKeys.Add(key);
                        }
                        continue;
                    }

                    lock (_lock)
                    {
                        // Remove the dirty marker only if this exact version is still the
                        // cached value.  A concurrent mutation remains dirty for retry.
                        if (!_disposed && IsCurrentVersionLocked(key, version))
                            _dirtyKeys.Remove(key);
                        else
                            allSucceeded = false;
                    }
                }
                // The linearization point: no accepted mutation since entry, no pending
                // operation (including an AutoSave/delete waiting on _writeLock), and no disposal.
                lock (_lock)
                    return allSucceeded && !_disposed && !_disposing
                        && _mutationVersion == mutationVersion && _dirtyKeys.Count == 0;
            }
        }

        /// <summary>
        /// Resolves the on-disk file for a key. Prefers the current FNV-1a filename;
        /// falls back to the legacy MD5 filename (A6) so pre-migration saves are still
        /// readable. The legacy file is migrated (re-saved under the new name) on read.
        /// Returns null only for confirmed absence; an unavailable canonical path cannot select an older backup.
        /// </summary>
        private string ResolveExistingFilePath(string key)
        {
            string newPath = GetFilePath(key);
            if (FileExistsForRead(newPath)) return newPath;
            if (FileExistsForRead(newPath + ".bak")) return newPath + ".bak";

            string legacyPath = GetLegacyFilePath(key);
            return legacyPath != null && FileExistsForRead(legacyPath) ? legacyPath : null;
        }

        private static bool FileExistsForRead(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return false; }
            // File.Exists hides access errors and directories. A missing/unqueryable parent
            // also cannot establish that this initialized store has no value for the key.
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException($"The save path '{path}' is a directory, not a file.");
            return true;
        }

        private void TryDeleteLegacyFile(string key)
        {
            try
            {
                string legacyPath = GetLegacyFilePath(key);
                if (legacyPath != null && File.Exists(legacyPath))
                    File.Delete(legacyPath);
            }
            catch (Exception ex)
            {
                NexusLog.WarnAlways($"[EncryptedStorage] Legacy file cleanup failed for key '{key}': {ex.Message}");
            }
        }

        /// <summary>
        /// Current filename for a key: FNV-1a 64-bit hash, hex-encoded (A6). FNV-1a is
        /// non-cryptographic and therefore FIPS-safe (MD5.Create() throws under FIPS
        /// enforcement). Filename hashing only needs determinism + low collision, not
        /// cryptographic strength, so the swap is a strict improvement.
        /// </summary>
        private string GetFilePath(string key)
        {
            if (_filePathCache.TryGetValue(key, out string cached)) return cached;

            string path = Path.Combine(_storageFolderPath, Fnv1aFileName(key));
            _filePathCache[key] = path;
            return path;
        }

        private static string Fnv1aFileName(string key)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            ulong hash = offsetBasis;
            foreach (char c in key)
            {
                hash ^= c;
                hash *= prime;
            }
            return hash.ToString("x16") + ".dat";
        }

        /// <summary>
        /// Legacy MD5-derived filename (pre-A6). Used only to read/migrate saves written
        /// by older builds. Returns null when MD5 is unavailable (FIPS enforcement) —
        /// in that case no legacy files can exist either.
        /// </summary>
        private string GetLegacyFilePath(string key)
        {
            try
            {
                using var md5 = MD5.Create();
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(key));
                string hashedFileName = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant() + ".dat";
                return Path.Combine(_storageFolderPath, hashedFileName);
            }
            catch (CryptographicException)
            {
                // FIPS-enforced platforms throw on MD5.Create(); treat as no legacy file.
                return null;
            }
        }

        /// <summary>
        /// Computes a full 32-byte HMAC-SHA256 over (IV || cipherText || keyName) using the
        /// current HMAC key. Binding the key name prevents a valid payload from being
        /// replayed or copied under a different key (file swap) — verification fails on read.
        /// </summary>
        private byte[] ComputeHmac(byte[] data, byte[] iv, string key)
        {
            using var hmac = new HMACSHA256(_hmacKey);
            hmac.TransformBlock(iv, 0, iv.Length, null, 0);
            byte[] keyBytes = Encoding.UTF8.GetBytes(key ?? string.Empty);
            hmac.TransformBlock(keyBytes, 0, keyBytes.Length, null, 0);
            hmac.TransformBlock(data, 0, data.Length, null, 0);
            hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hmac.Hash; // Full 32-byte HMAC-SHA256 output
        }

        /// <summary>
        /// Computes a full 32-byte HMAC-SHA256 over (IV || cipherText) using the specified key.
        /// </summary>
        private static byte[] ComputeHmacWithKey(byte[] data, byte[] iv, byte[] key)
        {
            using var hmac = new HMACSHA256(key);
            hmac.TransformBlock(iv, 0, iv.Length, null, 0);
            hmac.TransformBlock(data, 0, data.Length, null, 0);
            hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hmac.Hash; // Full 32-byte HMAC-SHA256 output
        }

        /// <summary>
        /// Constant-time hash comparison to prevent timing attacks.
        /// </summary>
        private static bool CompareHashes(byte[] a, byte[] b)
            => a.Length == b.Length && CompareHashes(a, b, a.Length);

        /// <summary>Constant-time comparison of the first <paramref name="length"/> bytes (a truncated HMAC).</summary>
        private static bool CompareHashes(byte[] a, byte[] b, int length)
        {
            if (a.Length < length || b.Length < length) return false;
            int diff = 0;
            for (int i = 0; i < length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    /// <summary>
    /// Saves every live <see cref="EncryptedStorageService"/> when the app pauses, on the main thread before
    /// <c>OnApplicationPause</c> returns: Unity has no static pause event, and a store must not depend on a Root for its
    /// pause save (issue #203). Created before the first scene loads in a player and in play mode, as
    /// <see cref="Nexus.Core.ContextQueueDrainer"/> is.
    /// </summary>
    [AddComponentMenu("")]
    [Preserve]
    internal sealed class StoragePauseSaver : MonoBehaviour
    {
        private static StoragePauseSaver s_instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Create()
        {
            if (s_instance != null) return;   // Unity's null: a saver destroyed with the last play session is made again
            var saverObject = new GameObject("[Nexus_StoragePauseSaver]");
            DontDestroyOnLoad(saverObject);
            s_instance = saverObject.AddComponent<StoragePauseSaver>();
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) EncryptedStorageService.StaticOnPause();
        }
    }
}
