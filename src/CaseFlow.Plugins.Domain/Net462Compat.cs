// Compile-time polyfills so the Domain sources build unchanged for net462 (Dataverse sandbox).
// Everything here is .NET Framework only: on net10.0 the BCL types are used. No runtime dependencies.
#if NETFRAMEWORK
using System.Globalization;

namespace System.Runtime.CompilerServices
{
    /// <summary>Enables <c>init</c> accessors and records.</summary>
    internal static class IsExternalInit
    {
    }

    /// <summary>Enables the <c>required</c> modifier.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute
    {
    }

    /// <summary>Emitted by the compiler together with <see cref="RequiredMemberAttribute"/>.</summary>
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute(string featureName) : Attribute
    {
        public const string RefStructs = nameof(RefStructs);
        public const string RequiredMembers = nameof(RequiredMembers);

        public string FeatureName { get; } = featureName;

        public bool IsOptional { get; init; }
    }

    /// <summary>Enables <c>[CallerArgumentExpression]</c> in the ThrowIfNull polyfill.</summary>
    [AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
    internal sealed class CallerArgumentExpressionAttribute(string parameterName) : Attribute
    {
        public string ParameterName { get; } = parameterName;
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    /// <summary>Lets constructors satisfy <c>required</c> members.</summary>
    [AttributeUsage(AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute
    {
    }
}

namespace System
{
    /// <summary>
    /// Minimal date-only value for net462, covering what the Domain needs: construction, conversion from a
    /// DateTime, equality and ordering. Dataverse returns DateOnly columns as DateTime; use
    /// <see cref="FromDateTime"/>.
    /// </summary>
    public readonly struct DateOnly : IEquatable<DateOnly>, IComparable<DateOnly>
    {
        private readonly int _dayNumber;

        public DateOnly(int year, int month, int day)
        {
            _dayNumber = (int)(new DateTime(year, month, day).Ticks / TimeSpan.TicksPerDay);
        }

        private DateOnly(int dayNumber)
        {
            _dayNumber = dayNumber;
        }

        public int DayNumber => _dayNumber;

        public int Year => ToDateTime().Year;

        public int Month => ToDateTime().Month;

        public int Day => ToDateTime().Day;

        public static DateOnly FromDateTime(DateTime dateTime) => new((int)(dateTime.Ticks / TimeSpan.TicksPerDay));

        public DateTime ToDateTime() => new(_dayNumber * TimeSpan.TicksPerDay, DateTimeKind.Unspecified);

        public bool Equals(DateOnly other) => _dayNumber == other._dayNumber;

        public override bool Equals(object? obj) => obj is DateOnly other && Equals(other);

        public override int GetHashCode() => _dayNumber;

        public int CompareTo(DateOnly other) => _dayNumber.CompareTo(other._dayNumber);

        public override string ToString() => ToDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static bool operator ==(DateOnly left, DateOnly right) => left._dayNumber == right._dayNumber;

        public static bool operator !=(DateOnly left, DateOnly right) => left._dayNumber != right._dayNumber;

        public static bool operator <(DateOnly left, DateOnly right) => left._dayNumber < right._dayNumber;

        public static bool operator >(DateOnly left, DateOnly right) => left._dayNumber > right._dayNumber;

        public static bool operator <=(DateOnly left, DateOnly right) => left._dayNumber <= right._dayNumber;

        public static bool operator >=(DateOnly left, DateOnly right) => left._dayNumber >= right._dayNumber;
    }
}

namespace CaseFlow.Plugins.Domain
{
    /// <summary>Static members that net462 lacks, exposed with the .NET 10 names (C# 14 extension members).</summary>
    internal static class FrameworkPolyfills
    {
        extension(ArgumentNullException)
        {
            public static void ThrowIfNull(
                object? argument,
                [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(argument))] string? paramName = null)
            {
                if (argument is null)
                {
                    throw new ArgumentNullException(paramName);
                }
            }
        }

        extension(Enum)
        {
            public static bool IsDefined<TEnum>(TEnum value)
                where TEnum : struct, Enum => Enum.IsDefined(typeof(TEnum), value);
        }

        extension(string)
        {
            public static string Create(IFormatProvider? provider, FormattableString formattable)
                => formattable.ToString(provider);
        }
    }
}
#endif
