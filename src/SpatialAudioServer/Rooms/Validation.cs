// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;

namespace SpatialAudioServer.Rooms;

/// <summary>Collects field errors and throws them together as a <see cref="DomainValidationException"/>.</summary>
internal sealed class Validation
{
    public const int MaxNameLength = 200;
    public const int MaxExternalIdLength = 200;
    public const int MaxMetadataBytes = 16 * 1024;
    public const double MaxGain = 4.0; // 1.0 = unity

    private readonly Dictionary<string, string[]> _errors = [];

    public Validation Required(string field, string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Add(field, "is required");
        }
        else if (value.Trim().Length > maxLength)
        {
            Add(field, $"must be at most {maxLength} characters");
        }
        return this;
    }

    public Validation Optional(string field, string? value, int maxLength)
    {
        if (value is not null && (value.Length > maxLength || string.IsNullOrWhiteSpace(value)))
        {
            Add(field, $"must be 1 to {maxLength} non-blank characters when given");
        }
        return this;
    }

    public Validation Range(string field, double? value, double min, double max)
    {
        if (value is { } v && (!double.IsFinite(v) || v < min || v > max))
        {
            Add(field, $"must be between {min} and {max}");
        }
        return this;
    }

    public Validation OneOf(string field, string? value, Func<string, bool> exists, IEnumerable<string> allowed)
    {
        if (value is not null && !exists(value))
        {
            Add(field, $"must be one of: {string.Join(", ", allowed)}");
        }
        return this;
    }

    /// <summary>A rule that the other helpers do not cover: fails <paramref name="field"/> unless <paramref name="ok"/>.</summary>
    /// <summary>An audio source's direction (not zero), shape (a known one; custom needs a cone), cone values and range.</summary>
    public Validation SourceShape(Vec3? direction, string? shape, SourceCone? cone, double? range, double? toeIn = null, string prefix = "")
    {
        Range($"{prefix}toeIn", toeIn, -90, 90);
        if (direction is { } d)
        {
            Check($"{prefix}direction", double.IsFinite(d.X) && double.IsFinite(d.Y) && double.IsFinite(d.Z)
                && Math.Abs(d.X) + Math.Abs(d.Y) + Math.Abs(d.Z) > 1e-9, "must be a direction, not zero");
        }
        var name = shape?.Trim().ToLowerInvariant();
        Check($"{prefix}shape", name is null || SourceShapes.Names.Contains(name), $"must be one of {string.Join(", ", SourceShapes.Names)}");
        Check($"{prefix}cone", name is null or SourceShapes.Custom || cone is null, "is only for the custom shape");
        if (cone is not null)
        {
            Range($"{prefix}cone.inner", cone.Inner, 0, 360);
            Range($"{prefix}cone.outer", cone.Outer, 0, 360);
            Range($"{prefix}cone.outerGain", cone.OuterGain, 0, 1);
            Range($"{prefix}cone.outerCutoff", cone.OuterCutoff, 20, 20000);
        }
        return Range($"{prefix}range", range, 0, 100_000);
    }

    public Validation Check(string field, bool ok, string message)
    {
        if (!ok)
        {
            Add(field, message);
        }
        return this;
    }

    public Validation Position(string field, Vec3? value)
    {
        if (value is not null && !(double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z)))
        {
            Add(field, "must have finite x, y and z");
        }
        return this;
    }

    public Validation Orientation(string field, Quat? value)
    {
        if (value is null)
        {
            return this;
        }
        var finite = double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z) && double.IsFinite(value.W);
        var length = Math.Sqrt(value.X * value.X + value.Y * value.Y + value.Z * value.Z + value.W * value.W);
        if (!finite || length < 1e-6)
        {
            Add(field, "must be a non-zero quaternion with finite x, y, z and w");
        }
        return this;
    }

    public Validation Metadata(string field, JsonObject? value)
    {
        if (value is not null && System.Text.Encoding.UTF8.GetByteCount(value.ToJsonString()) > MaxMetadataBytes)
        {
            Add(field, $"must be at most {MaxMetadataBytes} bytes of JSON");
        }
        return this;
    }

    public void ThrowIfInvalid()
    {
        if (_errors.Count > 0)
        {
            throw new DomainValidationException(_errors);
        }
    }

    private void Add(string field, string message) =>
        _errors[field] = _errors.TryGetValue(field, out var existing) ? [.. existing, message] : [message];
}
