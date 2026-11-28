using Newtonsoft.Json.Linq;

namespace HKRLReceiver.Core
{
    /// <summary>Counters describing everything the receiver has handled.  Mirrors the
    /// naming of the Python client's <c>ActionClientStats</c> where the concepts overlap.</summary>
    public sealed class ReceiverStats
    {
        public int Connections;
        public int Received;
        public int Accepted;
        public int Progress;
        public int Rejected;
        public int Completed;
        public int Cancelled;
        public int Errors;
        public int ForeignMessages;
        public int DuplicateCommands;
        public int ProtocolErrors;
        public int UnknownCancels;
        public int Releases;
        public int Resets;
        public int ResetFailures;

        public string ToJson()
        {
            var o = new JObject
            {
                ["connections"] = Connections,
                ["received"] = Received,
                ["accepted"] = Accepted,
                ["progress"] = Progress,
                ["rejected"] = Rejected,
                ["completed"] = Completed,
                ["cancelled"] = Cancelled,
                ["errors"] = Errors,
                ["foreign_messages"] = ForeignMessages,
                ["duplicate_commands"] = DuplicateCommands,
                ["protocol_errors"] = ProtocolErrors,
                ["unknown_cancels"] = UnknownCancels,
                ["releases"] = Releases,
                ["resets"] = Resets,
                ["reset_failures"] = ResetFailures,
            };
            return o.ToString(Newtonsoft.Json.Formatting.None);
        }
    }
}
