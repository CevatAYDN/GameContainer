using System;
using UnityEngine.Scripting;

namespace Nexus.Core
{
    /// <summary>
    /// Lightweight struct for Idle & Incremental games supporting numbers up to 1e(9*10^18).
    /// Stores number as mantissa * 10^exponent with auto-normalization and Idle suffix formatting (K, M, B, T, aa, ab...).
    /// A NaN or infinite input throws <see cref="ArgumentOutOfRangeException"/>, the conversion from <c>double</c> included,
    /// as division by zero throws (#196): <c>baseIncome * Math.Pow(1.15, level)</c> overflows a double, while
    /// <c>baseIncome * BigDouble.Pow(1.15, level)</c> does not.
    /// </summary>
    [Serializable]
    [Preserve]
    public struct BigDouble : IComparable, IComparable<BigDouble>, IEquatable<BigDouble>
    {
        public double Mantissa;
        public long Exponent;

        public static readonly BigDouble Zero = new BigDouble(0.0, 0);
        public static readonly BigDouble One = new BigDouble(1.0, 0);
        public static readonly BigDouble MaxValue = new BigDouble(9.99999999999999, long.MaxValue);
        public static readonly BigDouble MinValue = new BigDouble(-9.99999999999999, long.MaxValue);

        private static readonly string[] StandardSuffixes = new string[]
        {
            "", "K", "M", "B", "T", "aa", "ab", "ac", "ad", "ae", "af", "ag", "ah", "ai", "aj",
            "ak", "al", "am", "an", "ao", "ap", "aq", "ar", "as", "at", "au", "av", "aw", "ax", "ay", "az"
        };

        public BigDouble(double mantissa, long exponent = 0)
        {
            ThrowIfNotFinite(mantissa, nameof(mantissa));
            Mantissa = mantissa;
            Exponent = exponent;
            Normalize();
        }

        public BigDouble(double value)
        {
            ThrowIfNotFinite(value, nameof(value));
            if (value == 0.0)
            {
                Mantissa = 0.0;
                Exponent = 0;
            }
            else
            {
                Exponent = (long)Math.Floor(Math.Log10(Math.Abs(value)));
                Mantissa = value / Math.Pow(10, Exponent);
                Normalize();
            }
        }

        public BigDouble(long value) : this((double)value) { }
        public BigDouble(int value) : this((double)value) { }

        private static void ThrowIfNotFinite(double value, string name)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentOutOfRangeException(name, value, "A BigDouble must be finite; use BigDouble.Pow for powers a double cannot hold.");
        }

        private void Normalize()
        {
            // Inputs are finite (ThrowIfNotFinite). An infinite mantissa remains only for a subnormal input below
            // about 1e-308, whose 10^exponent underflows to 0 in the double constructor: it reads as zero.
            if (Mantissa == 0.0 || double.IsInfinity(Mantissa))
            {
                Mantissa = 0.0;
                Exponent = 0;
                return;
            }

            double absMantissa = Math.Abs(Mantissa);

            while (absMantissa >= 10.0)
            {
                // Clamp the exponent so a saturated value (e.g. MaxValue * 10,
                // where SaturateAddExponent already returned long.MaxValue) cannot
                // overflow to long.MinValue and silently corrupt the number. Once the
                // exponent is pinned at the boundary, further normalization is a no-op.
                if (Exponent == long.MaxValue) break;
                Mantissa /= 10.0;
                absMantissa /= 10.0;
                Exponent++;
            }

            while (absMantissa < 1.0 && absMantissa > 0.0)
            {
                if (Exponent == long.MinValue) break;
                Mantissa *= 10.0;
                absMantissa *= 10.0;
                Exponent--;
            }
        }

        public static BigDouble operator +(BigDouble a, BigDouble b)
        {
            if (a.Mantissa == 0.0) return b;
            if (b.Mantissa == 0.0) return a;

            // Whole numbers add in plain double: mantissa arithmetic left 10-8 = 1.9999999999999996.
            if (TryExactInteger(a, out double ia) && TryExactInteger(b, out double ib)) return new BigDouble(ia + ib);

            // Saturate the exponent difference instead of overflowing long.
            // a.Exponent - b.Exponent wraps when a.Exponent is near long.MaxValue and
            // b.Exponent is negative (e.g. MaxValue + (-0.1) silently returned -0.1).
            long diff = SaturateSubExponent(a.Exponent, b.Exponent);
            if (diff > 15) return a;
            if (diff < -15) return b;

            if (diff >= 0)
            {
                double m = a.Mantissa + (b.Mantissa / Math.Pow(10, diff));
                return new BigDouble(m, a.Exponent);
            }
            else
            {
                double m = b.Mantissa + (a.Mantissa / Math.Pow(10, -diff));
                return new BigDouble(m, b.Exponent);
            }
        }

        // shortcut: whole numbers below 2^53 only. The 1e-15 relative tolerance absorbs the representation error ((double)115 = 114.99999999999999, 1.2e-16); it also takes a fraction smaller than that for whole (0.1 at 1e14, about twice the mantissa's resolution there). Wider sums keep the mantissa path.
        private static bool TryExactInteger(BigDouble v, out double value)
        {
            value = 0;
            if (v.Exponent < 0 || v.Exponent > 15) return false;
            double raw = v.Mantissa * Math.Pow(10, v.Exponent);
            double r = Math.Round(raw);
            if (Math.Abs(raw - r) > Math.Abs(r) * 1e-15 || Math.Abs(r) >= 9007199254740992d) return false;
            value = r;
            return true;
        }

        public static BigDouble operator -(BigDouble a, BigDouble b)
        {
            return a + (-b);
        }

        public static BigDouble operator -(BigDouble a)
        {
            return new BigDouble(-a.Mantissa, a.Exponent);
        }

        public static BigDouble operator *(BigDouble a, BigDouble b)
        {
            if (a.Mantissa == 0.0 || b.Mantissa == 0.0) return Zero;
            // Saturate the exponent sum instead of overflowing long (MaxValue * anything
            // would otherwise wrap to a negative exponent and silently corrupt the value).
            return new BigDouble(a.Mantissa * b.Mantissa, SaturateAddExponent(a.Exponent, b.Exponent));
        }

        public static BigDouble operator /(BigDouble a, BigDouble b)
        {
            if (b.Mantissa == 0.0) throw new DivideByZeroException("Cannot divide BigDouble by Zero.");
            // Saturate the exponent difference instead of underflowing long.
            return new BigDouble(a.Mantissa / b.Mantissa, SaturateSubExponent(a.Exponent, b.Exponent));
        }

        /// <summary>
        /// <paramref name="value"/> to the power <paramref name="power"/>, computed in log10 space so the result can exceed
        /// a double (<c>BigDouble.Pow(1.15, 10000)</c> is about 9.5e606). A result above <see cref="MaxValue"/> saturates;
        /// a result too small for the exponent is zero. Throws <see cref="ArgumentOutOfRangeException"/> for a non-finite
        /// power or a negative value to a fractional power, and <see cref="DivideByZeroException"/> for zero to a negative power.
        /// </summary>
        public static BigDouble Pow(BigDouble value, double power)
        {
            ThrowIfNotFinite(power, nameof(power));
            if (power == 0.0) return One;
            if (value.Mantissa == 0.0)
            {
                if (power < 0.0) throw new DivideByZeroException("Cannot raise a zero BigDouble to a negative power.");
                return Zero;
            }
            bool negative = value.Mantissa < 0.0;
            if (negative && power != Math.Floor(power))
                throw new ArgumentOutOfRangeException(nameof(power), power, "A negative BigDouble has no real fractional power.");

            double log10 = (Math.Log10(Math.Abs(value.Mantissa)) + value.Exponent) * power;
            double exponent = Math.Floor(log10);
            bool negativeResult = negative && Math.Abs(power % 2.0) == 1.0;
            // (double)long.MaxValue rounds up to 2^63, so a floor below it fits a long.
            if (exponent >= (double)long.MaxValue) return negativeResult ? MinValue : MaxValue;
            if (exponent <= (double)long.MinValue) return Zero;
            double mantissa = Math.Pow(10.0, log10 - exponent);
            return new BigDouble(negativeResult ? -mantissa : mantissa, (long)exponent);
        }

        /// <summary>clamped exponent addition; never overflows long.</summary>
        private static long SaturateAddExponent(long a, long b)
        {
            if (b > 0 && a > long.MaxValue - b) return long.MaxValue;
            if (b < 0 && a < long.MinValue - b) return long.MinValue;
            return a + b;
        }

        /// <summary>clamped exponent subtraction (a - b); never overflows long.</summary>
        private static long SaturateSubExponent(long a, long b)
        {
            if (b < 0 && a > long.MaxValue + b) return long.MaxValue; // a - (negative) → a + |b|
            if (b > 0 && a < long.MinValue + b) return long.MinValue;
            return a - b;
        }

        public static bool operator >(BigDouble a, BigDouble b) => a.CompareTo(b) > 0;
        public static bool operator <(BigDouble a, BigDouble b) => a.CompareTo(b) < 0;
        public static bool operator >=(BigDouble a, BigDouble b) => a.CompareTo(b) >= 0;
        public static bool operator <=(BigDouble a, BigDouble b) => a.CompareTo(b) <= 0;
        public static bool operator ==(BigDouble a, BigDouble b) => a.Equals(b);
        public static bool operator !=(BigDouble a, BigDouble b) => !a.Equals(b);

        public static implicit operator BigDouble(double value) => new BigDouble(value);
        public static implicit operator BigDouble(long value) => new BigDouble(value);
        public static implicit operator BigDouble(int value) => new BigDouble(value);
        public static explicit operator double(BigDouble val) => val.Mantissa * Math.Pow(10, val.Exponent);

        public int CompareTo(object obj)
        {
            if (obj is BigDouble other) return CompareTo(other);
            throw new ArgumentException("Object is not a BigDouble.");
        }

        public int CompareTo(BigDouble other)
        {
            // Ordering logic, spelled out for clarity:
            //  1. Two zeros are equal (Normalize pins zero to mantissa 0/exponent 0).
            //  2. Any positive exceeds any non-positive; any negative is below any non-negative.
            //  3. Same sign → larger exponent wins; for NEGATIVE values the direction flips
            //     (-1e5 < -1e3), hence the Mantissa > 0 ternary on the exponent comparisons.
            //  4. Same sign + same exponent → plain mantissa comparison.
            if (Mantissa == 0.0 && other.Mantissa == 0.0) return 0;
            // Zero must be handled before the exponent comparison: zero is pinned to
            // exponent 0, so letting it fall through would compare exponents of
            // incomparable magnitudes (Zero vs 10 previously returned "0 > 10").
            if (Mantissa == 0.0) return other.Mantissa > 0 ? -1 : 1;
            if (other.Mantissa == 0.0) return Mantissa > 0 ? 1 : -1;
            if (Mantissa > 0 && other.Mantissa < 0) return 1;
            if (Mantissa < 0 && other.Mantissa > 0) return -1;

            if (Exponent > other.Exponent) return Mantissa > 0 ? 1 : -1;
            if (Exponent < other.Exponent) return Mantissa > 0 ? -1 : 1;

            return Mantissa.CompareTo(other.Mantissa);
        }

        // B1/B2-fix: Equals, GetHashCode and CompareTo now agree on a single exact
        // equality predicate (same Exponent AND exactly equal Mantissa). The previous
        // 1e-12 tolerance made Equals(a,b) true while GetHashCode(a) != GetHashCode(b),
        // violating the .NET object contract and corrupting Dictionary/HashSet lookups;
        // CompareTo also returned non-zero for values Equals considered equal, breaking
        // SortedSet/binary-search invariants. Exact comparison is consistent with
        // Normalize (mantissa always lands in [1,10)) and with the bit-exact
        // BitConverter round-trip used by SecureObservableBigDouble.
        public bool Equals(BigDouble other)
        {
            return Exponent == other.Exponent && Mantissa == other.Mantissa;
        }

        public override bool Equals(object obj)
        {
            return obj is BigDouble other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Mantissa, Exponent);
        }

        public static BigDouble Clamp(BigDouble value, BigDouble min, BigDouble max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        // Dynamic suffix generation for exponents beyond the static table
        // (aa..az). Idle games routinely exceed 1e90; generating ba, bb, ... keeps the
        // formatted output human-readable instead of falling back to scientific notation.
        private static string GetSuffix(long suffixIndex)
        {
            if (suffixIndex < StandardSuffixes.Length)
                return StandardSuffixes[suffixIndex];

            // Bijective base-26 alphabetic suffix continuing the table: aa=5 .. az=30,
            // then ba=31, bb=32, ... zz, aaa, ... The +22 offset aligns suffixIndex 5
            // with "aa" in the bijective numbering (m=27), so index 31 yields "ba"
            // instead of colliding with the table's "aa".
            long adjusted = suffixIndex + 22;
            var sb = new System.Text.StringBuilder(4);
            while (adjusted > 0)
            {
                adjusted--;
                sb.Insert(0, (char)('a' + (adjusted % 26)));
                adjusted /= 26;
            }
            return sb.ToString();
        }

        public string ToFormattedString()
        {
            if (Mantissa == 0.0) return "0";
            var culture = System.Globalization.CultureInfo.InvariantCulture;

            // A very negative exponent (e.g. -300) makes Math.Pow(10, Exponent)
            // underflow to 0.0, so the old code printed "0" for a genuinely non-zero
            // value. Route any exponent that would underflow the double through the
            // scientific fallback instead of the fixed-point path.
            if (Exponent < 3)
            {
                if (Exponent < -15)
                {
                    return $"{Mantissa.ToString("F2", culture)}e{Exponent}";
                }
                // Guard against Math.Pow underflow: if Exponent is very negative such
                // that 10^Exponent is subnormal/zero, fall back to the scientific format
                // which preserves non-zero magnitude for display purposes.
                double pow10 = Math.Pow(10, Exponent);
                if (pow10 == 0.0)
                {
                    return $"{Mantissa.ToString("F2", culture)}e{Exponent}";
                }
                // Fractional values (negative exponent) need decimal places — "F0"
                // printed every 0 < x < 1 as "0". Trailing zeros are trimmed.
                if (Exponent < 0)
                {
                    return (Mantissa * pow10).ToString("0.################", culture);
                }
                string whole = (Mantissa * pow10).ToString("F0", culture);
                // 999.6 rounds to "1000": shown as "1.00K", as the suffix path below does for 999.999K (#456).
                if (Exponent == 2 && whole.TrimStart('-') == "1000")
                    return $"{(Mantissa * pow10 / 1000).ToString("F2", culture)}{GetSuffix(1)}";
                return whole;
            }

            long suffixIndex = Exponent / 3;
            long remainder = Exponent % 3;

            double displayValue = Mantissa * Math.Pow(10, remainder);

            // Cap dynamic suffixes at a sane bound — beyond ~1e(26^6) the
            // suffix string itself becomes meaningless; scientific notation is clearer.
            const long MaxDynamicSuffixIndex = 1000000;
            if (suffixIndex <= MaxDynamicSuffixIndex)
            {
                string digits = displayValue.ToString("F2", culture);
                // 999.999K rounds to "1000.00": it is shown as "1.00M" (#314 R3-08). The check reads the formatted
                // text, so it follows the runtime's own rounding.
                if (Math.Abs(displayValue) >= 999 && digits.TrimStart('-').StartsWith("1000", StringComparison.Ordinal))
                {
                    digits = (displayValue / 1000).ToString("F2", culture);
                    suffixIndex++;
                }
                return $"{digits}{GetSuffix(suffixIndex)}";
            }

            return $"{Mantissa.ToString("F2", culture)}e{Exponent}";
        }

        public override string ToString()
        {
            return ToFormattedString();
        }
    }
}
