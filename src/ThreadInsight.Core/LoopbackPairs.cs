// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Sockets of the program that are connected to each other over loopback (ZeroMQ's signaler, asio's
    /// interrupter, any socket pair a program makes to wake one of its threads): a byte written to one
    /// wakes the thread waiting on the other. Found in the handle table: a socket is named by its peer
    /// ("127.0.0.1:52501") and carries its own local port, so A and B are a pair when A's peer port is B's
    /// local port and B's peer port is A's.
    /// </summary>
    public static class LoopbackPairs
    {
        /// <summary>The peer of each socket that has one in the process (both directions); empty: none.</summary>
        public static Dictionary<ulong, ulong> Of(IEnumerable<OsHandle> handles)
        {
            var peers = new Dictionary<ulong, ulong>();
            // Closed ones too: their pairing names the wakes of their traffic before the close (the handle table marks them
            // closed; a replay has only the last state of each, and pairs closed by then lost their wakes).
            var all = handles.ToList();
            // Unix sockets (ZeroMQ's pair on Windows): both ends named "unix <path>", one accepted, one connecting.
            // Exactly those two: a server with many clients on one path is no pair.
            foreach (var group in all.Where(h => h.Kind == HandleKind.Socket && h.Name.StartsWith("unix ", StringComparison.Ordinal)).GroupBy(h => h.Name))
            {
                var ends = group.ToList();
                if (ends.Count == 2 && ends[0].Accepted != ends[1].Accepted)
                {
                    peers[ends[0].Handle] = ends[1].Handle;
                    peers[ends[1].Handle] = ends[0].Handle;
                }
            }
            var sockets = all.Where(h => h.Kind == HandleKind.Socket && h.LocalPort > 0 && PeerPort(h.Name) > 0).ToList();
            if (sockets.Count < 2)
                return peers;
            // By (local port, peer port): the pair is its mirror image.
            var byPorts = new Dictionary<(int Local, int Peer), ulong>();
            foreach (var h in sockets)
                byPorts[(h.LocalPort, PeerPort(h.Name))] = h.Handle;
            foreach (var h in sockets)
                if (byPorts.TryGetValue((PeerPort(h.Name), h.LocalPort), out ulong other) && other != h.Handle)
                    peers[h.Handle] = other;
            return peers;
        }

        // "127.0.0.1:52501" or "[::1]:52501": the port, when the peer is this PC; else 0.
        static int PeerPort(string name)
        {
            if (!(name.StartsWith("127.", StringComparison.Ordinal) || name.StartsWith("[::1]", StringComparison.Ordinal) || name.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)))
                return 0;
            int colon = name.LastIndexOf(':');
            return colon > 0 && int.TryParse(name.Substring(colon + 1), out int port) ? port : 0;
        }
    }
}
