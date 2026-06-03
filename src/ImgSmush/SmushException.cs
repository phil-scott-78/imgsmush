// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush;

/// <summary>
/// Enumerates the reasons a managed quantization may fail.
/// </summary>
public enum QuantizationFailureReason
{
    /// <summary>
    /// The best achievable quality fell below the requested
    /// <see cref="SmushOptions.MinQuality"/>.
    /// </summary>
    QualityBelowMinimum,

    // (reserved for future reasons)
}

/// <summary>
/// Thrown when managed quantization cannot satisfy the requested constraints
/// (for example, the achieved quality is below <c>MinQuality</c>).
/// </summary>
public sealed class SmushException : Exception
{
    /// <summary>
    /// Creates the exception with a message and failure reason.
    /// </summary>
    /// <param name="message">Human-readable description.</param>
    /// <param name="reason">The structured failure reason.</param>
    public SmushException(string message, QuantizationFailureReason reason)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>The structured reason for the failure.</summary>
    public QuantizationFailureReason Reason { get; }
}
