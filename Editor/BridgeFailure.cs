using System;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// A command failure as the client sees it: a stable kind to branch on, a message to read, and
    /// optional structured detail.
    /// </summary>
    internal sealed class BridgeFailure
    {
        /// <summary>
        /// One of: badRequest, unauthorised, unknownCommand, commandFailed, editorBusy, timeout, internal.
        /// Clients branch on this rather than on the message.
        /// </summary>
        public string Kind;

        public string Message;
        public Json Details;

        public BridgeFailure(string kind, string message, Json details = null)
        {
            Kind = kind;
            Message = message;
            Details = details;
        }

        public Json ToJson()
        {
            Json error = Json.Object()
                .Set("kind", Kind ?? "commandFailed")
                .Set("message", Message ?? string.Empty);
            if (Details != null && !Details.IsNull) error.Set("details", Details);
            return error;
        }

        public static BridgeFailure FromException(Exception exception)
        {
            while (exception is System.Reflection.TargetInvocationException invocation &&
                   invocation.InnerException != null)
                exception = invocation.InnerException;

            while (exception is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
                exception = aggregate.InnerExceptions[0];

            if (exception is BridgeCommandException command)
                return new BridgeFailure(command.Kind, command.Message, command.Details);

            Json details = Json.Object().Set("exception", exception.GetType().FullName);
            if (!string.IsNullOrEmpty(exception.StackTrace)) details.Set("stack", exception.StackTrace);
            return new BridgeFailure("commandFailed", exception.GetType().Name + ": " + exception.Message, details);
        }
    }

    /// <summary>
    /// Thrown by a command that wants to fail with structured detail rather than just a message, for
    /// example compiler diagnostics from a snippet that did not build.
    /// </summary>
    internal sealed class BridgeCommandException : Exception
    {
        public string Kind { get; }
        public Json Details { get; }

        public BridgeCommandException(string message, Json details = null, string kind = "commandFailed")
            : base(message)
        {
            Details = details;
            Kind = kind;
        }
    }
}
