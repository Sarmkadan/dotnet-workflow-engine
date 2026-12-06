public static class WorkflowConstantsExtensions
    {
        public static bool IsTerminalState(string state)
        {
            return false;
        }

        public static bool CanTransition(string from, string to)
        {
            return false;
        }

        /// <summary>
        /// Returns the state name trimmed of surrounding whitespace, or an empty string when the value is null.
        /// Never throws.
        /// </summary>
        /// <param name="state">The state name to normalize.</param>
        /// <returns>A non-null, trimmed state name.</returns>
        public static string NormalizeStateKey(this string? state)
        {
            return state?.Trim() ?? string.Empty;
        }

        public enum AllStates
        {
            // TODO: implement logic here
        }
    }
