using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace GI_Subtitles.Common
{
    // Utf8JsonReader is a ref struct. Save its state between reads
    // to avoid buffering the entire 18 MB dialogue graph.
    public sealed class Utf8StreamJsonReader : IDisposable
    {
        private const int InitialBufferSize = 32 * 1024;

        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly int _maxBufferSize;

        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

        private byte[] _buffer;
        private bool _bomChecked;
        private int _dataLength;
        private int _consumed;
        private bool _isFinalBlock;
        private JsonReaderState _state;

        // Decode only requested strings so skipped records stay as bytes.
        private string _stringValue;
        private int _textStart = -1, _textLength;
        private readonly List<string> _names = [];
        private long _int64Value;
        private ulong _uint64Value;
        private bool _numberIsUnsigned;
        private bool _hasNumber;

        public Utf8StreamJsonReader(Stream stream, bool leaveOpen = false, bool strict = false, int maxBufferSize = int.MaxValue)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _leaveOpen = leaveOpen;
            _maxBufferSize = maxBufferSize;
            _buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
            _state = new JsonReaderState(new JsonReaderOptions
            {
                CommentHandling = strict ? JsonCommentHandling.Disallow : JsonCommentHandling.Skip,
                AllowTrailingCommas = !strict,
            });
        }

        public JsonTokenType TokenType { get; private set; } = JsonTokenType.None;

        public bool HasValue =>
            TokenType == JsonTokenType.String ||
            TokenType == JsonTokenType.Number ||
            TokenType == JsonTokenType.True ||
            TokenType == JsonTokenType.False;

        public bool Read()
        {
            while (true)
            {
                if (!_bomChecked)
                {
                    if (_dataLength - _consumed < Utf8Bom.Length && !_isFinalBlock)
                    {
                        if (!Refill()) return false;
                        continue;
                    }
                    SkipBomIfPresent();
                }

                bool ok = ReadFromBuffer(out bool needMore);
                if (ok) return true;
                if (!needMore) return false;
                if (!Refill()) return false;
            }
        }

        // Utf8JsonReader rejects the BOM written by DialogGraphDownloader.SaveCompactJson.
        private void SkipBomIfPresent()
        {
            _bomChecked = true;
            int available = _dataLength - _consumed;
            if (available < Utf8Bom.Length) return;
            for (int i = 0; i < Utf8Bom.Length; i++)
            {
                if (_buffer[_consumed + i] != Utf8Bom[i]) return;
            }
            _consumed += Utf8Bom.Length;
        }

        private bool ReadFromBuffer(out bool needMore)
        {
            needMore = false;
            var reader = new Utf8JsonReader(
                new ReadOnlySpan<byte>(_buffer, _consumed, _dataLength - _consumed),
                _isFinalBlock,
                _state);

            if (!reader.Read())
            {
                needMore = !_isFinalBlock;
                return false;
            }

            TokenType = reader.TokenType;
            _stringValue = null;
            _textStart = -1;
            _hasNumber = false;

            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                case JsonTokenType.String:
                    if (reader.ValueIsEscaped) _stringValue = reader.GetString();
                    else if (!Utf8.IsValid(reader.ValueSpan)) throw new InvalidOperationException("The JSON text is not valid UTF-8."); // as GetString does
                    else (_textStart, _textLength) = (_consumed + (int)reader.TokenStartIndex + 1, reader.ValueSpan.Length);
                    break;
                case JsonTokenType.Number:
                    if (reader.TryGetUInt64(out ulong u))
                    {
                        _uint64Value = u;
                        _int64Value = unchecked((long)u);
                        _numberIsUnsigned = true;
                        _hasNumber = true;
                    }
                    else if (reader.TryGetInt64(out long l))
                    {
                        _int64Value = l;
                        _uint64Value = unchecked((ulong)l);
                        _numberIsUnsigned = false;
                        _hasNumber = true;
                    }
                    else
                    {
                        _stringValue = reader.GetDouble().ToString(
                            System.Globalization.CultureInfo.InvariantCulture);
                    }
                    break;
                case JsonTokenType.Null:
                    break;
            }

            _state = reader.CurrentState;
            _consumed += (int)reader.BytesConsumed;
            return true;
        }

        // A subtree can span several buffer windows.
        public void Skip()
        {
            if (TokenType == JsonTokenType.PropertyName && !Read()) return;
            if (TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) return;
            _stringValue = null;
            _textStart = -1;
            while (true)
            {
                var reader = new Utf8JsonReader(
                    new ReadOnlySpan<byte>(_buffer, _consumed, _dataLength - _consumed),
                    _isFinalBlock,
                    _state);

                if (reader.TrySkip())
                {
                    TokenType = reader.TokenType;
                    _state = reader.CurrentState;
                    _consumed += (int)reader.BytesConsumed;
                    return;
                }

                if (_isFinalBlock || !Refill()) return;
            }
        }

        public string GetString()
        {
            if (_stringValue != null) return _stringValue;
            if (_textStart >= 0) return _stringValue = Decode(_buffer.AsSpan(_textStart, _textLength));
            if (_hasNumber)
            {
                return _numberIsUnsigned
                    ? _uint64Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : _int64Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return null;
        }

        public long GetInt64()
        {
            if (_hasNumber) return _int64Value;
            if (GetString() is { } text &&
                long.TryParse(text, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out long parsed))
                return parsed;
            return 0;
        }

        public ulong GetUInt64()
        {
            if (_hasNumber) return _uint64Value;
            if (GetString() is { } text &&
                ulong.TryParse(text, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong parsed))
                return parsed;
            return 0;
        }

        // Parse numeric names or strings without allocating a string.
        public bool TryGetUInt64Text(out ulong number)
        {
            if (_textStart < 0) return ulong.TryParse(_stringValue, System.Globalization.CultureInfo.InvariantCulture, out number);
            var text = _buffer.AsSpan(_textStart, _textLength);
            return ulong.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out number);
        }

        // The graph files repeat a handful of short names for each of their 440,000 nodes.
        private string Decode(ReadOnlySpan<byte> text)
        {
            if (TokenType != JsonTokenType.PropertyName || text.Length is 0 or > 8 || char.IsAsciiDigit((char)text[0]))
                return Encoding.UTF8.GetString(text);
            foreach (string known in _names)
                if (Ascii.Equals(text, known)) return known;
            string name = Encoding.UTF8.GetString(text);
            if (_names.Count < 8) _names.Add(name);
            return name;
        }

        private bool Refill()
        {
            int remaining = _dataLength - _consumed;

            if (remaining > 0 && _consumed > 0)
                Buffer.BlockCopy(_buffer, _consumed, _buffer, 0, remaining);

            _dataLength = remaining;
            _consumed = 0;

            if (_dataLength == _buffer.Length)
            {
                if (_buffer.Length > _maxBufferSize / 2)
                    throw new InvalidDataException("JSON token exceeds the buffer limit.");
                byte[] bigger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                Buffer.BlockCopy(_buffer, 0, bigger, 0, _dataLength);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = bigger;
            }

            int read = _stream.Read(_buffer, _dataLength, _buffer.Length - _dataLength);
            if (read <= 0)
            {
                if (_isFinalBlock) return false;
                _isFinalBlock = true;
                return true;
            }

            _dataLength += read;
            return true;
        }

        public void Dispose()
        {
            if (_buffer != null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
            }
            if (!_leaveOpen) _stream?.Dispose();
        }
    }
}
