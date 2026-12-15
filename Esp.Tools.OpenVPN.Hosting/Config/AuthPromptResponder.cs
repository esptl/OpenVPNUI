using System;
using System.Collections.Generic;

namespace Esp.Tools.OpenVPN.Hosting.Config
{
    // Credentials are retained only until the current pair of console prompts consumes them.
    internal sealed class AuthPromptResponder
    {
        private readonly object _sync = new object();
        private readonly Action<string> _writeLine;
        private readonly Action _requestCredentials;
        private string _username;
        private string _password;
        private Prompt _pending;
        private string _outputTail = string.Empty;
        private enum Prompt { None, Username, Password }

        public AuthPromptResponder(Action<string> writeLine, Action requestCredentials)
        {
            _writeLine = writeLine;
            _requestCredentials = requestCredentials;
        }

        public bool HasPendingRequest { get { lock (_sync) return _pending != Prompt.None; } }

        public bool SetCredentials(string username, string password)
        {
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return false;
            lock (_sync)
            {
                _username = username;
                _password = password;
                WritePending();
                return true;
            }
        }

        public void RequestUsername() { Request(Prompt.Username); }
        public void RequestPassword() { Request(Prompt.Password); }

        public void ReadOutput(string text)
        {
            const string usernamePrompt = "Enter Auth Username:";
            const string passwordPrompt = "Enter Auth Password:";
            var prompts = new List<Prompt>();
            lock (_sync)
            {
                var input = _outputTail + text;
                while (true)
                {
                    var username = input.IndexOf(usernamePrompt, StringComparison.Ordinal);
                    var password = input.IndexOf(passwordPrompt, StringComparison.Ordinal);
                    if (username < 0 && password < 0) break;
                    var isUsername = username >= 0 && (password < 0 || username < password);
                    var index = isUsername ? username : password;
                    prompts.Add(isUsername ? Prompt.Username : Prompt.Password);
                    input = input.Substring(index + (isUsername ? usernamePrompt.Length : passwordPrompt.Length));
                }
                var keep = Math.Max(usernamePrompt.Length, passwordPrompt.Length) - 1;
                _outputTail = input.Length > keep ? input.Substring(input.Length - keep) : input;
            }
            foreach (var prompt in prompts) Request(prompt);
        }

        private void Request(Prompt prompt)
        {
            bool request;
            lock (_sync)
            {
                _pending = prompt;
                request = !WritePending();
                if (request) _username = _password = null;
            }
            if (request) _requestCredentials();
        }

        private bool WritePending()
        {
            if (_pending == Prompt.None) return true;
            var value = _pending == Prompt.Username ? _username : _password;
            if (string.IsNullOrEmpty(value)) return false;
            var prompt = _pending;
            _pending = Prompt.None;
            if (prompt == Prompt.Username) _username = null;
            else _username = _password = null;
            _writeLine(value);
            return true;
        }

        public void Clear()
        {
            lock (_sync)
            {
                _username = _password = null;
                _pending = Prompt.None;
                _outputTail = string.Empty;
            }
        }
    }
}
