using System;
using System.IO;
using System.Security.Cryptography;

namespace GI_Subtitles.Services.Security
{
    // A hashing CryptoStream alone discards its input.
    // Forward the same ciphertext to disk while computing the tag.
    internal sealed class HmacForwardingStream : Stream
    {
        private readonly Stream _inner;
        private HMACSHA256 _hmac;
        private byte[] _finalHmac;
        private bool _disposed;

        public HmacForwardingStream(Stream inner, byte[] hmacKey)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _hmac = new HMACSHA256(hmacKey ?? throw new ArgumentNullException(nameof(hmacKey)));
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HmacForwardingStream));
            if (count <= 0) return;
            // Hash before forwarding. A null output buffer requests hashing only.
            _hmac.TransformBlock(buffer, offset, count, null, 0);
            _inner.Write(buffer, offset, count);
        }

        /// <summary>
        /// Finalize after the last write and before disposing the underlying stream.
        /// </summary>
        public byte[] FinalizeHmac()
        {
            if (_finalHmac != null) return _finalHmac;
            if (_hmac == null) throw new ObjectDisposedException(nameof(HmacForwardingStream));
            _hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            _finalHmac = _hmac.Hash;
            return _finalHmac;
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                try { _hmac?.Dispose(); } catch { }
                _hmac = null;
                // Leave the file open so EncryptingWriteStream can patch the header.
            }
            base.Dispose(disposing);
        }
    }

    // Call Complete before disposal only after a successful write. Disposal alone cannot distinguish success
    // from a mid-write exception, so it discards uncommitted output.
    internal sealed class EncryptingWriteStream : EncryptingStream
    {
        private readonly CryptoStream _cryptoStream;
        private readonly HmacForwardingStream _hmacStream;
        private readonly Aes _aes;
        private readonly FileStream _fileStream;
        private readonly string _tmpPath;
        private readonly string _finalPath;
        private bool _disposed;
        private bool _completed;

        public EncryptingWriteStream(
            CryptoStream cryptoStream,
            HmacForwardingStream hmacStream,
            Aes aes,
            FileStream fileStream,
            string tmpPath,
            string finalPath)
        {
            _cryptoStream = cryptoStream ?? throw new ArgumentNullException(nameof(cryptoStream));
            _hmacStream = hmacStream ?? throw new ArgumentNullException(nameof(hmacStream));
            _aes = aes ?? throw new ArgumentNullException(nameof(aes));
            _fileStream = fileStream ?? throw new ArgumentNullException(nameof(fileStream));
            _tmpPath = tmpPath ?? throw new ArgumentNullException(nameof(tmpPath));
            _finalPath = finalPath ?? throw new ArgumentNullException(nameof(finalPath));
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EncryptingWriteStream));
            _cryptoStream.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EncryptingWriteStream));
            _cryptoStream.Write(buffer, offset, count);
        }

        public override void Complete()
        {
            if (_completed) return;
            if (_disposed) throw new ObjectDisposedException(nameof(EncryptingWriteStream));

            // Include the final PKCS7 block in the HMAC.
            _cryptoStream.FlushFinalBlock();
            _cryptoStream.Dispose();

            byte[] tag = _hmacStream.FinalizeHmac();
            _hmacStream.Dispose();

            // Versions 1 and 2 share the same tag offset.
            _fileStream.Seek(ProtectedFileFormat.HmacOffset, SeekOrigin.Begin);
            _fileStream.Write(tag, 0, tag.Length);
            _fileStream.Flush(flushToDisk: true);   // a power cut after the swap must not leave zeros
            _fileStream.Dispose();
            _aes.Dispose();

            // A single rename preserves either the old or the new file across a crash.
            GI_Subtitles.Common.SafeFile.Replace(_tmpPath, _finalPath);

            _completed = true;
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;

            if (!disposing)
            {
                // Avoid disk access during finalization even if a temporary file remains.
                base.Dispose(false);
                return;
            }

            if (_completed)
            {
                base.Dispose(true);
                return;
            }

            // Release resources independently on abort.
            // Cleanup failures must not mask the caller's exception.
            try { _cryptoStream?.Dispose(); } catch { }
            try { _hmacStream?.Dispose(); } catch { }
            try { _fileStream?.Dispose(); } catch { }
            try { _aes?.Dispose(); } catch { }
            try { if (File.Exists(_tmpPath)) File.Delete(_tmpPath); } catch { }

            base.Dispose(true);
        }
    }
}
