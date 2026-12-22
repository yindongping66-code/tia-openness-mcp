using System;
using Newtonsoft.Json.Linq;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Structured worker error. Program.cs serializes this into JSON-RPC
    /// error.data as {code,message,retryable,outcomeUnknown,details}
    /// per docs/内部协议-v0.2.md. Never fake success: when a write may have
    /// partially applied, outcomeUnknown must be true and details must carry
    /// recovery information (backups, created/deleted objects, sandbox path).
    /// </summary>
    internal sealed class WorkerException : Exception
    {
        public string Code { get; private set; }
        public bool Retryable { get; private set; }
        public bool OutcomeUnknown { get; private set; }
        public JObject Details { get; private set; }

        public WorkerException(string code, string message)
            : this(code, message, false, false, null)
        {
        }

        public WorkerException(string code, string message, bool retryable, bool outcomeUnknown, JObject details)
            : base(message)
        {
            Code = code;
            Retryable = retryable;
            OutcomeUnknown = outcomeUnknown;
            Details = details ?? new JObject();
        }

        public JObject ToData()
        {
            return new JObject
            {
                ["code"] = Code,
                ["message"] = Message,
                ["retryable"] = Retryable,
                ["outcomeUnknown"] = OutcomeUnknown,
                ["details"] = Details.DeepClone()
            };
        }

        public static WorkerException Validation(string message)
        {
            return new WorkerException("VALIDATION_ERROR", message);
        }

        public static WorkerException Validation(string message, JObject details)
        {
            return new WorkerException("VALIDATION_ERROR", message, false, false, details);
        }

        public static WorkerException PolicyDenied(string message)
        {
            return new WorkerException("POLICY_DENIED", message);
        }

        public static WorkerException SafetyDenied(string message)
        {
            return new WorkerException("SAFETY_DENIED", message, false, false,
                new JObject { ["risk"] = "R4", ["recovery"] = "Safety/F 域操作必须由人工在 TIA Portal 中按安全流程完成，Worker 硬拒绝且不受任何开关放行。" });
        }

        public static WorkerException NotFound(string message)
        {
            return new WorkerException("NOT_FOUND", message);
        }

        public static WorkerException Ambiguous(string message, JObject details)
        {
            return new WorkerException("AMBIGUOUS_TARGET", message, false, false, details);
        }

        public static WorkerException Conflict(string message, JObject details)
        {
            return new WorkerException("CONFLICT", message, false, false, details);
        }

        public static WorkerException Unsupported(string message)
        {
            return new WorkerException("UNSUPPORTED", message);
        }

        public static WorkerException Unsupported(string message, JObject details)
        {
            return new WorkerException("UNSUPPORTED", message, false, false, details);
        }
    }
}
