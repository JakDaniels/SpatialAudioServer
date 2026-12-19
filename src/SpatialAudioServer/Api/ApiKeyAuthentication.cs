// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Api;

/// <summary>Why an API key was refused.</summary>
public enum KeyRefusal
{
    Unknown,
    Revoked,
    Expired,
}

/// <param name="Id">The key: its id, or "bootstrap" for the configured ones.</param>
/// <param name="Label">Also for a revoked or expired key; null for one the server does not know.</param>
/// <param name="Refused">Null: the key is good.</param>
public sealed record ApiKeyCheck(string? Id, string? Label, KeyRefusal? Refused = null);

/// <summary>Checks a presented control-API key against the configured bootstrap keys, then the SQLite keys.</summary>
public sealed class ApiKeyValidator
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly byte[][] _bootstrapHashes;
    private readonly ApiKeyStore _store;
    private readonly TimeProvider _time;

    public ApiKeyValidator(IOptions<AuthOptions> options, ApiKeyStore store, TimeProvider time)
    {
        _bootstrapHashes = options.Value.ApiKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => SHA256.HashData(Encoding.UTF8.GetBytes(k)))
            .ToArray();
        _store = store;
        _time = time;
    }

    public ApiKeyCheck Check(string key)
    {
        // Compare hashes in constant time so response timing does not reveal how much of a key matched.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var bootstrap = false;
        foreach (var candidate in _bootstrapHashes)
        {
            bootstrap |= CryptographicOperations.FixedTimeEquals(hash, candidate);
        }
        if (bootstrap)
        {
            return new ApiKeyCheck("bootstrap", "bootstrap");
        }

        if (_store.Find(Convert.ToHexStringLower(hash)) is not { } record)
        {
            return new ApiKeyCheck(null, null, KeyRefusal.Unknown);
        }
        var now = _time.GetUtcNow();
        if (record.RevokedAt is not null || record.ExpiresAt <= now)
        {
            return new ApiKeyCheck(record.Id.ToString(), record.Label, record.RevokedAt is not null ? KeyRefusal.Revoked : KeyRefusal.Expired);
        }
        if (record.LastUsedAt is not { } used || now - used > TouchInterval)
        {
            _store.Touch(record.Id);
        }
        return new ApiKeyCheck(record.Id.ToString(), record.Label);
    }
}

/// <summary>Authentication scheme for the control API: <c>X-Api-Key: key</c> or <c>Authorization: Bearer key</c>.</summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyValidator validator,
    Connections connections)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string HeaderName = "X-Api-Key";

    /// <summary>The claim with the key's id (<see cref="ApiKeyCheck.Id"/>).</summary>
    public const string KeyIdClaim = "sas:key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Signalling carries join/session tokens in Authorization: Bearer, not API keys; don't try them as keys.
        if (Request.Path.StartsWithSegments("/signal"))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        string? key = Request.Headers[HeaderName];
        if (string.IsNullOrEmpty(key))
        {
            var authorization = Request.Headers.Authorization.ToString();
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                key = authorization["Bearer ".Length..].Trim();
            }
        }
        if (string.IsNullOrEmpty(key))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var check = validator.Check(key);
        if (check.Refused is { } why)
        {
            connections.Refused(Context, why, check.Label);
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, check.Label!), new Claim(KeyIdClaim, check.Id!)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
