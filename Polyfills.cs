using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace System
{
    public readonly struct Index : IEquatable<Index>
    {
        private readonly int _value;

        public Index(int value, bool fromEnd = false)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _value = fromEnd ? ~value : value;
        }

        private Index(int value) => _value = value;

        public static Index Start => new Index(0, false);
        public static Index End => new Index(~0);
        public static Index FromStart(int value) => new Index(value, false);
        public static Index FromEnd(int value) => new Index(value, true);
        public int Value => _value < 0 ? ~_value : _value;
        public bool IsFromEnd => _value < 0;

        public int GetOffset(int length)
        {
            var offset = _value;
            if (IsFromEnd) offset = length + _value + 1;
            return offset;
        }

        public static implicit operator Index(int value) => new Index(value, false);
        public bool Equals(Index other) => _value == other._value;
        public override bool Equals(object? obj) => obj is Index other && Equals(other);
        public override int GetHashCode() => ~_value;
        public static bool operator ==(Index left, Index right) => left.Equals(right);
        public static bool operator !=(Index left, Index right) => !left.Equals(right);
        public override string ToString() => IsFromEnd ? "^" + Value : Value.ToString();
    }

    public readonly struct Range : IEquatable<Range>
    {
        public Index Start { get; }
        public Index End { get; }

        public Range(Index start, Index end)
        {
            Start = start;
            End = end;
        }

        public static Range All => new Range(Index.Start, Index.End);
        public static Range StartAt(Index start) => new Range(start, Index.End);
        public static Range EndAt(Index end) => new Range(Index.Start, end);

        public (int Offset, int Length) GetOffsetAndLength(int length)
        {
            var start = Start.GetOffset(length);
            var end = End.GetOffset(length);
            if ((uint)end > (uint)length || (uint)start > (uint)end)
                throw new ArgumentOutOfRangeException(nameof(length));
            return (start, end - start);
        }

        public bool Equals(Range other) => Start.Equals(other.Start) && End.Equals(other.End);
        public override bool Equals(object? obj) => obj is Range other && Equals(other);
        public override int GetHashCode() => unchecked((Start.GetHashCode() * 397) ^ End.GetHashCode());
        public static bool operator ==(Range left, Range right) => left.Equals(right);
        public static bool operator !=(Range left, Range right) => !left.Equals(right);
        public override string ToString() => Start + ".." + End;
    }
}

namespace CleanDrop
{
    internal static class CompatExtensions
    {
        public static bool Contains(this string self, string value, StringComparison comparison)
            => self.IndexOf(value, comparison) >= 0;

        public static bool Contains(this string self, char value)
            => self.IndexOf(value) >= 0;

        public static bool StartsWith(this string self, char value)
            => self.Length > 0 && self[0] == value;

        public static bool EndsWith(this string self, char value)
            => self.Length > 0 && self[self.Length - 1] == value;

        public static string HashHex(this byte[] data, int length)
        {
            using var sha = SHA256.Create();
            var hex = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
            if (length > 0 && length < hex.Length)
                return hex[..length].ToLowerInvariant();
            return hex.ToLowerInvariant();
        }

        public static string Sha256Hex(this string text, int length = 0)
            => Encoding.UTF8.GetBytes(text).HashHex(length);

        public static async Task WaitForExitAsync(this Process process, CancellationToken cancellationToken = default)
        {
            if (process.HasExited) return;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler onExited = (_, _) => tcs.TrySetResult(true);

            try
            {
                process.EnableRaisingEvents = true;
                process.Exited += onExited;
                if (process.HasExited)
                {
                    tcs.TrySetResult(true);
                    return;
                }

                using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
                {
                    await tcs.Task.ConfigureAwait(false);
                }
            }
            finally
            {
                try { process.Exited -= onExited; } catch { }
            }
        }

        public static async Task<string> ReadToEndAsync(this StreamReader reader, CancellationToken cancellationToken)
        {
            var readTask = reader.ReadToEndAsync();
            if (!cancellationToken.CanBeCanceled)
                return await readTask.ConfigureAwait(false);

            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetResult(true)))
            {
                var completed = await Task.WhenAny(readTask, canceled.Task).ConfigureAwait(false);
                if (completed != readTask)
                {
                    _ = readTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await readTask.ConfigureAwait(false);
        }

        public static void KillTree(this Process process)
        {
            try
            {
                var psi = new ProcessStartInfo("taskkill.exe", $"/PID {process.Id} /T /F")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var killer = Process.Start(psi);
                killer?.WaitForExit(5000);
            }
            catch { }

            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch { }
        }
    }
}
