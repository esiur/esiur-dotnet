/*
 
Copyright (c) 2017 Ahmed Kh. Zamil

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.


*/
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Esiur.Resource;
using Esiur.Net.Sockets;
using Esiur.Core;
using Esiur.Protocol;

namespace Esiur.Net.Http;

public class EpOverWebsocket : HttpFilter
{
    //[Attribute]
    public EpServer Server
    {
        get;
        set;
    }

    public override AsyncReply<bool> Execute(HttpConnection sender)
    {

        if (sender.IsWebsocketRequest())
        {
            if (Server == null)
                return new AsyncReply<bool>(false);

            // The handshake is already answered: all that is left is to close.
            if (!Server.IsOriginAllowed(sender.Request?.Headers["Origin"]))
            {
                sender.Close();
                return new AsyncReply<bool>(true);
            }

            var tcpSocket = sender.Unassign();

            if (tcpSocket == null)
                return new AsyncReply<bool>(false);

            var httpServer = sender.Parent;
            var wsSocket = new WSocket(tcpSocket);
            httpServer.Remove(sender);

            var EPConnection = new EpConnection();

            Server.Add(EPConnection);
            EPConnection.Assign(wsSocket);
            wsSocket.Begin();

            return new AsyncReply<bool>(true);
        }

        return new AsyncReply<bool>(false);

    }

    public override AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext context = null)
    {
        return new AsyncReply<bool>(true);
    }
}

