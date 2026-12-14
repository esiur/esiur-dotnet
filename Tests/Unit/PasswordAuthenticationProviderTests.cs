using Esiur.AspNetCore;
using Esiur.Core;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit;

public sealed class PasswordAuthenticationProviderTests
{
    [Fact]
    public void ProtocolName_HasNoLegacyPublicAlias()
    {
        var publicProtocolConstants = typeof(PasswordAuthenticationProvider)
            .GetFields(System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => Assert.IsType<string>(field.GetRawConstantValue()))
            .ToArray();

        Assert.Equal(new[] { PasswordAuthenticationProvider.ProtocolName },
            publicProtocolConstants);
    }

    [Fact]
    public void CreateCredential_GeneratesFreshSaltAndExpectedProtocolHash()
    {
        var password = new byte[] { 1, 2, 3, 4, 5 };

        var first = PasswordAuthenticationProvider.CreateCredential(password);
        var second = PasswordAuthenticationProvider.CreateCredential(password);

        Assert.Equal(32, first.Salt.Length);
        Assert.Equal(32, first.Hash.Length);
        Assert.Equal(
            PasswordAuthenticationHandler.ComputeSha3(
                password.Concat(first.Salt).ToArray()),
            first.Hash);
        Assert.False(first.Salt.SequenceEqual(second.Salt));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, password);
    }

    [Fact]
    public void CreateCredential_RejectsMissingOrEmptyPassword()
    {
        Assert.Throws<ArgumentNullException>(() =>
            PasswordAuthenticationProvider.CreateCredential(null!));
        Assert.Throws<ArgumentException>(() =>
            PasswordAuthenticationProvider.CreateCredential(Array.Empty<byte>()));
    }

    [Fact]
    public void DefaultLoginAndLogout_Accept()
    {
        var provider = new PasswordAuthenticationProvider();

        Assert.True(provider.Login(new Session()).Wait());
        Assert.True(provider.Logout(new Session()).Wait());
    }

    [Fact]
    public void UnknownAccountCredential_IsStablePerIdentityAndUnlinkable()
    {
        var provider = new UnknownAccountProbe();
        var other = new UnknownAccountProbe();

        var first = provider.Unknown("missing", "example");
        var again = provider.Unknown("missing", "example");
        var otherIdentity = provider.Unknown("other", "example");
        var otherDomain = provider.Unknown("missing", "elsewhere");

        Assert.Equal(32, first.Hash.Length);
        Assert.Equal(32, first.Salt.Length);
        Assert.Equal(first.Hash, again.Hash);
        Assert.Equal(first.Salt, again.Salt);
        Assert.NotEqual(first.Hash, otherIdentity.Hash);
        Assert.NotEqual(first.Salt, otherIdentity.Salt);
        Assert.NotEqual(first.Hash, otherDomain.Hash);
        Assert.NotEqual(first.Hash, first.Salt);

        // The keys belong to the provider instance.
        Assert.NotEqual(first.Hash, other.Unknown("missing", "example").Hash);
    }

    [Fact]
    public void CallbackProvider_CanBeDerivedFrom()
    {
        var known = PasswordAuthenticationProvider.CreateCredential(new byte[] { 1, 2, 3 });
        var provider = new DerivedCallbackProvider(known);

        Assert.Equal(known.Hash, provider.GetHostedAccountCredential("known", "example").Hash);

        var unknown = provider.GetHostedAccountCredential("missing", "example");
        Assert.Equal(32, unknown.Hash.Length);
        Assert.Equal(unknown.Hash, provider.GetHostedAccountCredential("missing", "example").Hash);
        Assert.Null(provider.GetHostedAccountCredential(new string('i', 513), "example").Hash);

        Assert.False(provider.Login(new Session()).Wait());
    }

    sealed class UnknownAccountProbe : PasswordAuthenticationProvider
    {
        public PasswordHash Unknown(string identity, string domain)
            => CreateUnknownAccountCredential(identity, domain);
    }

    sealed class DerivedCallbackProvider(PasswordHash known) : CallbackPasswordAuthenticationProvider
    {
        protected override PasswordHash? FindCredential(string identity, string domain)
            => identity == "known" ? known : null;

        public override AsyncReply<bool> Login(Session session) => new(false);
    }
}
