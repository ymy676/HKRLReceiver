using System;

namespace HKRLReceiver.Core
{
    /// <summary>Where the receiver listens, and which game instance it belongs to.</summary>
    public sealed class ReceiverOptions
    {
        /// <summary>This receiver's instance id.  Commands stamped with any other id are
        /// foreign and are discarded, so two instances can never consume each other's input.</summary>
        public string InstanceId = "hollow_knight_0";

        /// <summary>Interface to bind.  Loopback by default -- the endpoint is per-instance
        /// and local, never exposed on the network.</summary>
        public string Host = "127.0.0.1";

        /// <summary>TCP port.  0 asks the OS for a free port (used by tests).</summary>
        public int Port = 9000;

        public string Endpoint => Host + ":" + Port;

        /// <summary>Parse a <c>"host:port"</c> endpoint.  Throws for anything else, so a
        /// malformed config fails loudly rather than binding somewhere unintended.</summary>
        public static void ParseEndpoint(string endpoint, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(endpoint))
                throw new ArgumentException("endpoint must be 'host:port'");

            int colon = endpoint.LastIndexOf(':');
            if (colon <= 0 || colon == endpoint.Length - 1)
                throw new ArgumentException("endpoint must be 'host:port', got '" + endpoint + "'");

            host = endpoint.Substring(0, colon);
            string portText = endpoint.Substring(colon + 1);
            if (!int.TryParse(portText, out port) || port < 0 || port > 65535)
                throw new ArgumentException("endpoint port must be 0..65535, got '" + portText + "'");
        }

        public static ReceiverOptions FromEndpoint(string endpoint, string instanceId)
        {
            ParseEndpoint(endpoint, out string host, out int port);
            return new ReceiverOptions { InstanceId = instanceId, Host = host, Port = port };
        }
    }
}
