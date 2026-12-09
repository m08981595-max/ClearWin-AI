using System;
using System.IO;

namespace ClearWin
{
    /// <summary>
    /// Test isolation. The test runner builds real SmartAgent instances, so without
    /// this helper they wrote to the live %LOCALAPPDATA%\ClearWin folder: they mixed
    /// test decisions into the user's ai_decisions.jsonl and wrote thousands of
    /// "Access is denied" lines into clearwin.log.
    ///
    /// The redirect only activates when CLEARWIN_TEST_MODE=1 AND
    /// CLEARWIN_TEST_DATA_DIR is set. The shipping app never sets either value.
    /// </summary>
    internal static class TestSandbox
    {
        public static string DataRoot(string leaf, string fallback)
        {
            try
            {
                if (!string.Equals(Environment.GetEnvironmentVariable("CLEARWIN_TEST_MODE"), "1", StringComparison.Ordinal))
                    return fallback;

                string root = Environment.GetEnvironmentVariable("CLEARWIN_TEST_DATA_DIR");
                if (string.IsNullOrEmpty(root)) return fallback;

                string path = Path.Combine(root, leaf);
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                return path;
            }
            catch
            {
                return fallback;
            }
        }
    }
}
