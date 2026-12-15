#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Esiur.Core;
using Esiur.Data;
using Esiur.Misc;
using Esiur.Net.Packets;
using Esiur.Security.Authority.Providers;

namespace Esiur.Protocol;

// Session tokens (docs/session-token.md): the Token request a node answers, and the calls a
// client makes to get, renew and revoke a token.
partial class EpConnection
{
    readonly object _tokenPermitsLock = new object();
    double _tokenPermits = -1;
    long _tokenPermitsTimestamp;

    /// <summary>
    /// <c>Token</c> is rate controlled apart from calls: a bucket of
    /// <see cref="SessionTokenOptions.RequestsPerMinute"/> permits, refilled evenly over a minute.
    /// </summary>
    bool TakeTokenPermit(int perMinute)
    {
        if (perMinute <= 0)
            return true;

        lock (_tokenPermitsLock)
        {
            var now = Stopwatch.GetTimestamp();

            if (_tokenPermits < 0)
                _tokenPermits = perMinute;
            else
            {
                var elapsed = (now - _tokenPermitsTimestamp) / (double)Stopwatch.Frequency;
                _tokenPermits = Math.Min(perMinute, _tokenPermits + elapsed * perMinute / 60.0);
            }

            _tokenPermitsTimestamp = now;

            if (_tokenPermits < 1)
                return false;

            _tokenPermits -= 1;
            return true;
        }
    }

    // ---- the node ---------------------------------------------------------------------------

    void EpRequestToken(uint callback, PlainTdu? tdu)
    {
        var provider = Server?.SessionTokenProvider;

        // A node without a token store does not list SessionToken and answers the request, with
        // or without arguments, so that a caller that sends it anyway is told at once
        // (docs/session-token.md, "Compatibility").
        if (provider == null)
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.NotSupported,
                "Session tokens are not supported.");
            return;
        }

        if (!TakeTokenPermit(provider.Options.RequestsPerMinute))
        {
            DenyRateControlledRequest(callback, "Too many Token requests.");
            return;
        }

        if (!TryReadTokenRequest(tdu, out var action, out var args))
        {
            SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError,
                "The arguments of Token could not be read.");
            return;
        }

        switch (action)
        {
            case SessionTokenAction.Issue:
                {
                    if (args.Length < 3
                        || !TryReadLifetime(args[1], out var lifetime)
                        || !(args[2] == null || args[2] is string))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError,
                            "Issue takes a lifetime (UInt32 or Null) and a label (String or Null).");
                        return;
                    }

                    var label = (string?)args[2];
                    if (label != null && label.Length > SessionTokenAuthenticationProvider.MaximumLabelLength)
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError,
                            $"A label is at most {SessionTokenAuthenticationProvider.MaximumLabelLength} characters.");
                        return;
                    }

                    Answer(callback, provider.Issue(_session, lifetime, label));
                    return;
                }

            case SessionTokenAction.Renew:
                {
                    if (args.Length < 2 || !(args[1] == null || args[1] is string))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError,
                            "Renew takes an id (String or Null).");
                        return;
                    }

                    Answer(callback, provider.Renew(_session, (string?)args[1]));
                    return;
                }

            case SessionTokenAction.Revoke:
                {
                    if (args.Length < 2 || !(args[1] == null || args[1] is string))
                    {
                        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.ParseError,
                            "Revoke takes an id (String or Null).");
                        return;
                    }

                    var session = _session;

                    provider.RevokeOwn(session, (string?)args[1]).Then(result =>
                    {
                        SendReply(EpPacketReply.Completed, callback, (object)new object[] { (uint)result.Count });

                        foreach (var closed in result.Sessions)
                        {
                            // This connection's own session ends after its answer is out.
                            if (ReferenceEquals(closed, session))
                                Task.Delay(100).ContinueWith(_ => CloseTransport());
                            else
                                closed.Close();
                        }
                    }).Error(ex => SendTokenError(callback, ex));
                    return;
                }
        }
    }

    void Answer(uint callback, AsyncReply<SessionTokenRecord> reply)
    {
        reply.Then(token => SendReply(EpPacketReply.Completed, callback, token.Id, token.Expiry))
             .Error(ex => SendTokenError(callback, ex));
    }

    void SendTokenError(uint callback, Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is AsyncException { Type: ErrorType.Management } refusal && refusal.Code != 0)
            {
                SendError(ErrorType.Management, callback, (ushort)refusal.Code, refusal.Message);
                return;
            }
        }

        Global.Log("EpConnection:Token", LogType.Warning, ex.Message);
        SendError(ErrorType.Management, callback, (ushort)ExceptionCode.GeneralFailure, "The token request failed.");
    }

    /// <summary>
    /// The arguments are a list whose first item is the action; the first three items are read
    /// and any after them ignored, so an item can be added later.
    /// </summary>
    bool TryReadTokenRequest(PlainTdu? tdu, out SessionTokenAction action, out object?[] args)
    {
        action = default;
        args = Array.Empty<object>();

        if (tdu == null)
            return false;

        try
        {
            var value = tdu.Value;
            (_, _, args) = DataDeserializer.LimitedCountListParser(value.Data, value.PayloadOffset,
                value.PayloadLength, Instance.Warehouse, 3);
        }
        catch
        {
            return false;
        }

        if (args.Length == 0 || !TryReadInteger(args[0], out var number) || number < 0 || number > 2)
            return false;

        action = (SessionTokenAction)number;
        return true;
    }

    static bool TryReadLifetime(object? value, out uint? seconds)
    {
        seconds = null;

        if (value == null)
            return true;

        // A token that has expired when it is issued is never what a caller means; 0 is refused
        // rather than read as the default, which would give more than was asked.
        if (!TryReadInteger(value, out var number) || number < 1 || number > uint.MaxValue)
            return false;

        seconds = (uint)number;
        return true;
    }

    static bool TryReadInteger(object? value, out long number)
    {
        number = 0;

        switch (value)
        {
            case byte or sbyte or short or ushort or int or uint or long:
                number = Convert.ToInt64(value);
                return true;
            case ulong unsigned when unsigned <= long.MaxValue:
                number = (long)unsigned;
                return true;
            default:
                return false;
        }
    }

    // ---- the caller -------------------------------------------------------------------------

    /// <summary>
    /// Asks the node for a session token (<c>Token</c> Issue) and computes its secret from this
    /// session's key. Keep the result and connect with it later through a
    /// <see cref="SessionTokenCredentialProvider"/>; the password is then no longer needed.
    /// </summary>
    /// <param name="lifetime">How long the token should work; <c>null</c> for the node's
    /// default. The node may give less: <see cref="SessionToken.Expiry"/> says what it gave.</param>
    /// <param name="label">Text the node shows when it lists tokens, such as the device; at most
    /// 128 characters.</param>
    /// <remarks>Fails with <c>NotSupported</c>, without sending anything, when the node does not
    /// list <see cref="EpFeature.SessionToken"/>.</remarks>
    public AsyncReply<SessionToken> RequestToken(TimeSpan? lifetime = null, string? label = null)
    {
        object? seconds = null;

        if (lifetime is { } value)
        {
            if (value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(lifetime), "A lifetime must be positive.");
            seconds = (uint)Math.Min(uint.MaxValue, Math.Ceiling(value.TotalSeconds));
        }

        if (label != null && label.Length > SessionTokenAuthenticationProvider.MaximumLabelLength)
            throw new ArgumentException(
                $"A label is at most {SessionTokenAuthenticationProvider.MaximumLabelLength} characters.", nameof(label));

        return SendTokenRequest(SessionTokenAction.Issue, seconds, label);
    }

    /// <summary>
    /// Replaces the token this session was opened with by a new one (<c>Token</c> Renew), with the
    /// same label, attributes and lifetime; the old one stops working. The new secret is computed
    /// from this session's key. When this connection connects with a
    /// <see cref="SessionTokenCredentialProvider"/>, its token is replaced too, so reconnects use
    /// the new one; store the result where the old one was kept.
    /// </summary>
    public AsyncReply<SessionToken> RenewToken()
        => SendTokenRequest(SessionTokenAction.Renew, null, null);

    /// <summary>
    /// Revokes a token of this session's account (<c>Token</c> Revoke): with no id, the token this
    /// session was opened with, which signs out; the node then closes this connection, and its
    /// <see cref="SessionTokenCredentialProvider"/> is cleared so that it does not reconnect. The
    /// number revoked, 0 or 1.
    /// </summary>
    public AsyncReply<int> RevokeToken(string? id = null)
    {
        var reply = new AsyncReply<int>();

        if (!Supports(EpFeature.SessionToken))
        {
            reply.TriggerError(TokensNotSupported());
            return reply;
        }

        var credentials = _authenticationProvider as SessionTokenCredentialProvider;
        var own = credentials?.Token?.Id;

        SendRequest(EpPacketRequest.Token, (byte)SessionTokenAction.Revoke, id).Then(result =>
        {
            int count;
            try
            {
                count = Convert.ToInt32(((object[])result)[0]);
            }
            catch (Exception ex)
            {
                reply.TriggerError(MalformedTokenReply(ex));
                return;
            }

            if (credentials != null && own != null && (id == null || id == own)
                && string.Equals(credentials.Token?.Id, own, StringComparison.Ordinal))
                credentials.Token = null;

            reply.Trigger(count);
        }).Error(ex => reply.TriggerError(ex));

        return reply;
    }

    AsyncReply<SessionToken> SendTokenRequest(SessionTokenAction action, object? argument, string? label)
    {
        var reply = new AsyncReply<SessionToken>();

        if (!Supports(EpFeature.SessionToken))
        {
            reply.TriggerError(TokensNotSupported());
            return reply;
        }

        // The node derives the secret from the key of this session as it is when the request
        // arrives; the copy is of the same key.
        var key = _session?.Key == null ? null : (byte[])_session.Key.Clone();

        var request = action == SessionTokenAction.Issue
            ? SendRequest(EpPacketRequest.Token, (byte)action, argument, label)
            : SendRequest(EpPacketRequest.Token, (byte)action, argument);

        request.Then(result =>
        {
            byte[]? secret = null;
            byte[]? idBytes = null;

            try
            {
                if (key == null || key.Length == 0)
                    throw new AsyncException(ErrorType.Management, (ushort)ExceptionCode.AccessDenied,
                        "This session has no session key to derive a token from.");

                var items = (object[])result;
                var id = (string)items[0];
                var expiry = (DateTime)items[1];

                if (!SessionTokenDerivation.TryDecodeId(id, out idBytes))
                    throw new FormatException("The token id is not 22 characters of base64url.");

                secret = SessionTokenDerivation.DeriveSecret(key, idBytes);
                var token = new SessionToken(id, secret, expiry.ToUniversalTime());

                if (action == SessionTokenAction.Renew
                    && _authenticationProvider is SessionTokenCredentialProvider credentials)
                {
                    credentials.Token = token;
                    if (_authenticationContext != null)
                        _authenticationContext.InitiatorIdentity = token.Id;
                }

                reply.Trigger(token);
            }
            catch (AsyncException ex)
            {
                reply.TriggerError(ex);
            }
            catch (Exception ex)
            {
                reply.TriggerError(MalformedTokenReply(ex));
            }
            finally
            {
                if (secret != null) Array.Clear(secret, 0, secret.Length);
                if (idBytes != null) Array.Clear(idBytes, 0, idBytes.Length);
                Array.Clear(key ?? Array.Empty<byte>(), 0, key?.Length ?? 0);
            }
        }).Error(ex =>
        {
            if (key != null)
                Array.Clear(key, 0, key.Length);
            reply.TriggerError(ex);
        });

        return reply;
    }

    static AsyncException TokensNotSupported()
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.NotSupported,
            "The node does not list the SessionToken feature.");

    static AsyncException MalformedTokenReply(Exception ex)
        => new AsyncException(ErrorType.Management, (ushort)ExceptionCode.ParseError,
            $"The reply to Token could not be read: {ex.Message}");
}
