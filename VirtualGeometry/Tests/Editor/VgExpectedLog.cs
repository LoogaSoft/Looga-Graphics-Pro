using System;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry.Tests
{
    /// <summary>
    /// Takes the expected message of a test scope, so the console does not show the warnings and errors that a test
    /// causes on purpose. Other messages go to the console as before, so an unexpected error still fails the test.
    /// </summary>
    /// <remarks>
    /// <c>LogAssert.Expect</c> passes the test, but the console still shows the message. Use this class for a message
    /// that the code under test logs in the scope (not in a later frame).
    /// </remarks>
    internal sealed class VgExpectedLog : ILogHandler, IDisposable
    {
        private readonly ILogHandler _console;
        private readonly LogType _type;
        private readonly Regex _pattern;
        private int _count;

        public VgExpectedLog(LogType type, string pattern)
        {
            _type = type;
            _pattern = new Regex(pattern);
            _console = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = this;
        }

        /// <summary>Fails the test when the scope logged no expected message.</summary>
        public void AssertLogged()
        {
            Assert.That(_count, Is.GreaterThan(0), $"No {_type} message matched '{_pattern}'.");
        }

        public void LogFormat(LogType logType, Object context, string format, params object[] args)
        {
            string message = args == null || args.Length == 0 ? format : string.Format(format, args);
            if (logType == _type && _pattern.IsMatch(message))
            {
                _count++;
                return;
            }
            _console.LogFormat(logType, context, format, args);
        }

        public void LogException(Exception exception, Object context)
        {
            _console.LogException(exception, context);
        }

        public void Dispose()
        {
            Debug.unityLogger.logHandler = _console;
        }
    }
}
