using System;
using System.Security.Cryptography;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// A device key change or tampering can invalidate the HMAC. Download a fresh copy.
    /// </summary>
    public static class CryptoFailure
    {
        public static bool IsCryptographic(Exception ex)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is CryptographicException)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A truncated or zero-filled header indicates damage.
        /// A file held by another process does not.
        /// </summary>
        public static bool IsDamaged(Exception ex) =>
            !SafeFile.IsHeld(ex) && SafeFile.Any(ex, e => e is System.IO.InvalidDataException);
    }
}
