using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace InariOnline.Core.Localization
{
    // Schema 1 only uses objects, strings and positive integers.
    internal sealed class LanguageJsonReader
    {
        private readonly string _json;
        private int _offset;

        internal LanguageJsonReader(string json)
        {
            _json = json ?? throw new ArgumentNullException(nameof(json));
            if (_json.Length > 0 && _json[0] == '\uFEFF') _offset = 1;
        }

        internal void ReadObject(Action<string> readProperty)
        {
            Expect('{');
            if (Take('}')) return;

            var properties = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                string name = ReadString();
                if (!properties.Add(name)) throw Error("Duplicate JSON property.");
                Expect(':');
                readProperty(name);
            } while (Take(','));

            Expect('}');
        }

        internal string ReadString()
        {
            Expect('"');
            var value = new StringBuilder();
            while (_offset < _json.Length)
            {
                char c = _json[_offset++];
                if (c == '"') return value.ToString();
                if (c < ' ') throw Error("Unescaped control character in a JSON string.");
                value.Append(c == '\\' ? ReadEscape() : c);
            }
            throw Error("Unterminated JSON string.");
        }

        internal int ReadPositiveInteger()
        {
            SkipWhitespace();
            int start = _offset;
            if (start == _json.Length || _json[start] < '1' || _json[start] > '9')
                throw Error("Expected a positive integer.");

            while (_offset < _json.Length && _json[_offset] >= '0' && _json[_offset] <= '9') _offset++;
            if (!int.TryParse(_json.Substring(start, _offset - start), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                throw Error("JSON integer is out of range.");
            return value;
        }

        internal void ExpectEnd()
        {
            SkipWhitespace();
            if (_offset != _json.Length) throw Error("Unexpected data after the JSON object.");
        }

        internal InvalidDataException Error(string message) => new InvalidDataException($"{message} (offset {_offset})");

        private char ReadEscape()
        {
            if (_offset == _json.Length) throw Error("Incomplete JSON escape.");
            switch (_json[_offset++])
            {
                case '"': return '"';
                case '\\': return '\\';
                case '/': return '/';
                case 'b': return '\b';
                case 'f': return '\f';
                case 'n': return '\n';
                case 'r': return '\r';
                case 't': return '\t';
                case 'u': return ReadUnicodeEscape();
                default: throw Error("Invalid JSON escape.");
            }
        }

        private char ReadUnicodeEscape()
        {
            if (_json.Length - _offset < 4) throw Error("Incomplete JSON Unicode escape.");
            int value = 0;
            for (int i = 0; i < 4; i++)
            {
                char c = _json[_offset++];
                int digit;
                if (c >= '0' && c <= '9') digit = c - '0';
                else if (c >= 'a' && c <= 'f') digit = c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') digit = c - 'A' + 10;
                else throw Error("Invalid JSON Unicode escape.");
                value = value * 16 + digit;
            }
            return (char)value;
        }

        private void Expect(char c)
        {
            if (!Take(c)) throw Error($"Expected '{c}'.");
        }

        private bool Take(char c)
        {
            SkipWhitespace();
            if (_offset >= _json.Length || _json[_offset] != c) return false;
            _offset++;
            return true;
        }

        private void SkipWhitespace()
        {
            while (_offset < _json.Length)
            {
                char c = _json[_offset];
                if (c != ' ' && c != '\t' && c != '\n' && c != '\r') return;
                _offset++;
            }
        }
    }
}
