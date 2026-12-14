using Esiur.Core;
using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Security.Authority
{
    public interface IAuthenticationProvider
    {
        public IAuthenticationHandler 
            CreateAuthenticationHandler(AuthenticationContext context);

        public string DefaultName { get; }

        /// <summary>
        /// Asked once the handshake of <paramref name="session"/> succeeded, before the session is
        /// published and before any request of the peer is served. Answer <c>true</c> to accept
        /// it. <c>false</c>, an error or a <c>null</c> reply refuses it: a responder answers the
        /// peer as it answers wrong credentials (<c>ErrorTerminate</c>, "Authentication error."),
        /// the pending open fails with <c>AccessDenied</c> and the connection closes. The
        /// authentication deadline still runs while the reply is pending. Asked on both sides of a
        /// connection that authenticated with this provider.
        /// </summary>
        AsyncReply<bool> Login(Session session);

        /// <summary>
        /// Told when a session this provider accepted ends on a server. A notification: the
        /// reply is not waited for and does not change anything.
        /// </summary>
        AsyncReply<bool> Logout(Session session);

    }
}
