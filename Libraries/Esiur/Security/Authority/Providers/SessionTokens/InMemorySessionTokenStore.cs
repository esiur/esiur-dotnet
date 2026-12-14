#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Esiur.Core;
using Esiur.Data;

namespace Esiur.Security.Authority.Providers;

/// <summary>
/// An <see cref="ISessionTokenStore"/> that keeps tokens in memory: they are lost when the
/// process ends, which signs every client out. Answers synchronously. Records go in and come out
/// as copies, so a caller cannot change a stored token by holding a record.
/// </summary>
public sealed class InMemorySessionTokenStore : ISessionTokenStore
{
    readonly object _lock = new object();
    readonly Dictionary<string, SessionTokenRecord> _tokens = new Dictionary<string, SessionTokenRecord>(StringComparer.Ordinal);

    /// <summary>The number of tokens held, expired ones included.</summary>
    public int Count
    {
        get { lock (_lock) return _tokens.Count; }
    }

    public AsyncReply<bool> Add(SessionTokenRecord token)
    {
        if (token == null) throw new ArgumentNullException(nameof(token));

        lock (_lock)
        {
            if (_tokens.ContainsKey(token.Id))
                return new AsyncReply<bool>(false);
            _tokens.Add(token.Id, token.Clone());
            return new AsyncReply<bool>(true);
        }
    }

    public AsyncReply<SessionTokenRecord?> Find(string id)
    {
        lock (_lock)
            return new AsyncReply<SessionTokenRecord?>(
                id != null && _tokens.TryGetValue(id, out var token) ? token.Clone() : null);
    }

    public AsyncReply<bool> Touch(string id, DateTime lastUsed)
    {
        lock (_lock)
        {
            if (id == null || !_tokens.TryGetValue(id, out var token))
                return new AsyncReply<bool>(false);
            token.LastUsed = lastUsed;
            return new AsyncReply<bool>(true);
        }
    }

    public AsyncReply<bool> Replace(string oldId, SessionTokenRecord token)
    {
        if (token == null) throw new ArgumentNullException(nameof(token));

        lock (_lock)
        {
            if (oldId == null || !_tokens.ContainsKey(oldId)
                || (!string.Equals(oldId, token.Id, StringComparison.Ordinal) && _tokens.ContainsKey(token.Id)))
                return new AsyncReply<bool>(false);

            Wipe(_tokens[oldId]);
            _tokens.Remove(oldId);
            _tokens[token.Id] = token.Clone();
            return new AsyncReply<bool>(true);
        }
    }

    public AsyncReply<int> Remove(string id)
    {
        lock (_lock)
        {
            if (id == null || !_tokens.TryGetValue(id, out var token))
                return new AsyncReply<int>(0);
            Wipe(token);
            _tokens.Remove(id);
            return new AsyncReply<int>(1);
        }
    }

    public AsyncReply<int> RemoveAll(string identity, string domain)
    {
        lock (_lock)
        {
            var ids = _tokens.Values.Where(x => Owns(x, identity, domain)).Select(x => x.Id).ToArray();
            foreach (var id in ids)
            {
                Wipe(_tokens[id]);
                _tokens.Remove(id);
            }
            return new AsyncReply<int>(ids.Length);
        }
    }

    public AsyncReply<SessionTokenRecord[]> List(string identity, string domain)
    {
        lock (_lock)
            return new AsyncReply<SessionTokenRecord[]>(
                _tokens.Values.Where(x => Owns(x, identity, domain)).Select(x => x.Clone()).ToArray());
    }

    public AsyncReply<bool> SetAttributes(string id, Map<string, object> attributes)
    {
        lock (_lock)
        {
            if (id == null || !_tokens.TryGetValue(id, out var token))
                return new AsyncReply<bool>(false);
            token.Attributes = attributes == null ? null : new Map<string, object>(attributes);
            return new AsyncReply<bool>(true);
        }
    }

    static bool Owns(SessionTokenRecord token, string identity, string domain)
        => string.Equals(token.Identity, identity, StringComparison.Ordinal)
           && string.Equals(token.Domain ?? string.Empty, domain ?? string.Empty, StringComparison.Ordinal);

    static void Wipe(SessionTokenRecord token)
    {
        if (token.Verifier != null)
            Array.Clear(token.Verifier, 0, token.Verifier.Length);
    }
}
