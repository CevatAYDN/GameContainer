namespace Nexus.Core.Services
{
    /// <summary>What a read found (issue #147).</summary>
    public enum StorageReadStatus
    {
        /// <summary>The key holds a value.</summary>
        Present,
        /// <summary>The key was never written, or was deleted: a first run for that key.</summary>
        Absent,
        /// <summary>The key's data is there but cannot be read: tampered, written under another seed or on another phone, or damaged.</summary>
        Unreadable,
    }

    /// <summary>
    /// A thin abstraction for small persistent game data: models do not depend on UnityEngine.PlayerPrefs, and EditMode tests
    /// replace it with an in-memory fake.
    /// </summary>
    public interface IPlayerPrefsService
    {
        int GetInt(string key, int defaultValue = 0);
        void SetInt(string key, int value);
        bool GetBool(string key, bool defaultValue = false);
        void SetBool(string key, bool value);
        string GetString(string key, string defaultValue = "");
        void SetString(string key, string value);
        float GetFloat(string key, float defaultValue = 0f);
        void SetFloat(string key, float value);
        long GetLong(string key, long defaultValue = 0L);
        void SetLong(string key, long value);
        // Older adapters already implement string persistence. Default numeric support
        // must round-trip through that contract instead of silently discarding writes.
        BigDouble GetBigDouble(string key, BigDouble defaultValue = default)
        {
            return BigDoubleStorageCodec.Decode(GetString(key, null), defaultValue);
        }
        void SetBigDouble(string key, BigDouble value)
        {
            SetString(key, BigDoubleStorageCodec.Encode(value));
        }
        /// <summary>
        /// Reads a value and says which case it is: <see cref="StorageReadStatus.Present"/>, <see cref="StorageReadStatus.Absent"/>
        /// or <see cref="StorageReadStatus.Unreadable"/>. A store whose values are always readable (PlayerPrefs, memory) answers
        /// Present or Absent; <c>EncryptedStorageService</c> reports a value that fails its check as Unreadable (issue #147).
        /// </summary>
        StorageReadStatus TryGetString(string key, out string value)
        {
            value = HasKey(key) ? GetString(key, null) : null;
            return value != null ? StorageReadStatus.Present : StorageReadStatus.Absent;
        }

        bool HasKey(string key);
        void DeleteKey(string key);
        void Save();
        /// <summary>
        /// Commits pending changes and confirms success only when the store supports confirmation.
        /// The default is false: a void <see cref="Save"/> cannot prove persistence.
        /// This is not a transaction across keys; related state and its receipt id need one atomic blob.
        /// </summary>
        bool TrySave() => false;

        /// <summary>
        /// Commits pending changes as <see cref="Save"/> does and answers false only when one of <paramref name="keys"/> could not be
        /// written or deleted; a failure of another key does not count, and that key stays pending for the next save (issue #466).
        /// A store that cannot tell answers true, as its void <see cref="Save"/> never reported a failure.
        /// </summary>
        bool TrySaveKeys(System.Collections.Generic.IReadOnlyCollection<string> keys)
        {
            Save();
            return true;
        }

        /// <summary>
        /// True when <see cref="TrySaveKeys"/> really confirms each named key (issue #469). Receipt-keyed earnings then confirm
        /// only their wallet key, so another key that cannot be written does not fail them; otherwise they confirm with the
        /// global <see cref="TrySave"/>. Answer true only when <see cref="TrySaveKeys"/> reports each named key's own write
        /// failure; a <see cref="TrySaveKeys"/> that only calls <see cref="Save"/> does not qualify.
        /// </summary>
        bool CanConfirmKeys => false;

        /// <summary>
        /// False when the store can confirm no write at all: it keeps the default <see cref="TrySave"/> and cannot report a failure
        /// (<c>UnityPlayerPrefsService</c>). Receipt-keyed earnings (<c>EarnOnce</c>, <c>EarnBigOnce</c>) refuse such a store with a
        /// <see cref="System.NotSupportedException"/> before changing anything (issue #475). The default is true, so a custom store
        /// keeps working; answer false only for a store whose <see cref="TrySave"/> can never succeed.
        /// </summary>
        bool CanConfirmSaves => true;

        /// <summary>
        /// Raised once per key after a successful import replaced it (issue #505): <c>EncryptedStorageService.ImportEncryptedSaveData</c>
        /// raises it after its locks are released. A live service that caches the key (the economy) re-reads it instead of
        /// writing its RAM value over the import. A custom store needs no member: the default never raises it.
        /// </summary>
        event System.Action<string> KeyImported { add { } remove { } }

        /// <summary>
        /// Takes the keys whose import is committed but whose <see cref="KeyImported"/> has not finished (issue #505); each import is
        /// handed out once, to the first caller; a key appears once per pending import, so two imports of one key give it twice.
        /// A service that keeps its
        /// own copy of a key (the economy) takes these in before it writes or judges anything. The default is none; a decorator
        /// around <c>EncryptedStorageService</c> forwards this and <see cref="HoldImports"/>, or the economy cannot see them.
        /// </summary>
        string[] TakeUnannouncedImportedKeys() => System.Array.Empty<string>();

        /// <summary>
        /// Opens a scope in which no import of this store commits (issue #505): a writer that read its value before an import cannot
        /// write that old value over it. Dispose it when the writes are done; it must not wait for an import. The default is null
        /// (<c>using</c> accepts it): the store has no imports.
        /// </summary>
        System.IDisposable HoldImports() => null;
    }

    /// <summary>Opt-in confirmation for consumers whose throwing callback retains a delivery receipt.</summary>
    public static class PlayerPrefsSaveExtensions
    {
        /// <summary>
        /// Throws when persistence failed or cannot be confirmed. Existing void Save behavior is unchanged.
        /// Call before returning from a reward callback or acknowledging a startup receipt.
        /// </summary>
        public static void SaveOrThrow(this IPlayerPrefsService store)
        {
            if (store == null) throw new System.ArgumentNullException(nameof(store));
            if (!store.TrySave())
                throw new System.IO.IOException("The store could not confirm saving all pending changes.");
        }
    }

    /// <summary>
    /// Integer save format: invariant culture, so a value written under one device locale reads
    /// under another (a culture whose NegativeSign is U+2212 wrote "−5", which "-" cultures cannot parse).
    /// Reads fall back to the current culture, then to any culture's minus sign, for values saved before the format was fixed.
    /// </summary>
    internal static class IntegerStorageCodec
    {
        internal static string Encode(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        internal static bool TryDecode(string stored, out long value)
            => long.TryParse(stored, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value)
               || long.TryParse(stored, out value)
               || (stored != null && long.TryParse(NormalizeLegacySign(stored), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value));

        // Legacy negatives: U+2212 MINUS SIGN (sv, nb, fi, ...) and bidi marks before the sign (ar U+061C, fa/he U+200E/U+200F).
        private static string NormalizeLegacySign(string stored)
            => stored.Replace("؜", "").Replace("‎", "").Replace("‏", "").Replace('−', '-');
    }

    /// <summary>Shared, finite-only codec for the existing mantissa;exponent save format.</summary>
    internal static class BigDoubleStorageCodec
    {
        internal static string Encode(BigDouble value)
        {
            if (double.IsNaN(value.Mantissa) || double.IsInfinity(value.Mantissa))
                throw new System.ArgumentOutOfRangeException(nameof(value), "Stored numbers must be finite.");
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            return value.Mantissa.ToString("R", culture) + ";" + value.Exponent.ToString(culture);
        }

        internal static BigDouble Decode(string stored, BigDouble defaultValue)
        {
            if (stored == null) return defaultValue;
            string[] parts = stored.Split(';');
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            if (parts.Length != 2 || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float, culture, out double mantissa)
                || double.IsNaN(mantissa) || double.IsInfinity(mantissa)
                || !long.TryParse(parts[1], System.Globalization.NumberStyles.Integer, culture, out long exponent)) return defaultValue;
            return new BigDouble(mantissa, exponent);
        }
    }
}
