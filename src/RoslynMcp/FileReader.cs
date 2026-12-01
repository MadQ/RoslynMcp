using System.Text;

namespace RoslynMcp;

/// <summary>
///     A read refused because the file holds more than the caller's limit. An
///     <see cref="IOException"/>, so every guard that already catches a failed read catches this
///     one too.
/// </summary>
internal sealed class FileTooLargeException : IOException
{
	internal FileTooLargeException(string path, long limit)
		: base($"'{Path.GetFileName(path)}' is larger than {FileReader.Describe(limit)}, the limit for this read.")
	{
		FilePath = path;
		Limit    = limit;
	}
	
	internal string FilePath { get; }
	internal long   Limit    { get; }
}

/// <summary>
///     A file an edit refuses because its bytes are of no one encoding (#601): UTF-8 sequences
///     beside bytes that are no UTF-8, as a UTF-8 file that a tool of another code page wrote a
///     line into has, or a UTF-16 or UTF-32 mark over bytes that are not valid in it. No encoding
///     writes such bytes back as they were. An
///     <see cref="IOException"/>, as <see cref="FileTooLargeException"/> is.
/// </summary>
internal sealed class MixedEncodingException : IOException
{
	internal MixedEncodingException(string path)
		: base($"'{Path.GetFileName(path)}' is of no one encoding (UTF-8 mixed with bytes of another code page, or a byte order mark over bytes that are not valid in its encoding), so no encoding writes it back as it was, and it was not edited. Nothing was written.")
	{
	}
}

/// <summary>
///     Centralised entry point for whole-file reads in RoslynMcp, the counterpart of
///     <see cref="FileWriter"/>: every read takes a limit, and a file that holds more than it is
///     refused with <see cref="FileTooLargeException"/> instead of being read into memory (#230).
/// </summary>
/// <remarks>
///     <para>
///         The limit is enforced on the bytes actually read, never on <see cref="FileInfo.Length"/>
///         alone. A device reports no length (<c>/dev/zero</c> is 0 bytes long and never ends), a
///         file can grow while it is read, and a file with no newline at all would make a line
///         reader build one endless string. The length, where the stream has one, only refuses an
///         oversized file early and sizes the buffer.
///     </para>
///     <para>
///         Symbolic links and other reparse points are followed like any other path, on purpose:
///         linked dotfiles and linked source folders are ordinary, and the workspace boundary
///         (<see cref="SecurityBoundary"/>) already decides which paths a tool may name. What is
///         not guarded against is a link to a named pipe: on Linux and macOS opening a FIFO waits
///         in <c>open()</c> for a writer, before any read could be bounded. A repository able to
///         plant one already controls what the server is run on; that is accepted.
///     </para>
///     Decoding matches <see cref="File.ReadAllText(string)"/>: a byte order mark selects UTF-8,
///     UTF-16 or UTF-32, and a file without one is read as UTF-8.
/// </remarks>
internal static class FileReader
{
	/// <summary>
	///     The limit for small files the server reads to learn something — git metadata, a run
	///     counter, a <c>.gitignore</c>. A file past it is not a config file.
	/// </summary>
	internal const long ConfigLimit = 1024 * 1024;
	
	/// <summary>
	///     The limit for files read as content: a file an edit tool changes or a tool returns, a
	///     backup snapshot, a project or solution file, an agent's own config file (Claude Code's
	///     <c>~/.claude.json</c> keeps a history and runs to several megabytes).
	/// </summary>
	internal const long DocumentLimit = 64 * 1024 * 1024;
	
	/// <summary>
	///     The limit for a file read line by line and never held whole
	///     (<see cref="OpenLines"/>). Memory is not what it guards: it ends the read of a file
	///     without an end, a link to a device that never stops producing bytes.
	/// </summary>
	internal const long StreamLimit = 2L * 1024 * 1024 * 1024;
	
	/// <summary>
	///     Opens <paramref name="path"/> for a streaming read that throws
	///     <see cref="FileTooLargeException"/> once more than <paramref name="maxBytes"/> bytes have
	///     come out of it. For readers that stop early (the first lines of a project file) or parse
	///     straight from a stream.
	/// </summary>
	internal static Stream OpenRead(string path, long maxBytes) => BoundedStream.Open(path, maxBytes, FileOptions.None, ReadSharing);
	
	/// <summary>
	///     Opens <paramref name="path"/> to read its lines one at a time (#327, #401), up to
	///     <see cref="StreamLimit"/> bytes and <see cref="TextLineReader.LineLimit"/> characters a
	///     line, decoded as <see cref="Decode"/> decodes the whole file (#601): the encoding is
	///     chosen for the file by one pass over its bytes first (<see cref="StreamedEncodingOf"/>),
	///     since a decoder that goes a piece at a time cannot know whether the file is legacy, and
	///     read UTF-8 where a byte pair of a legacy file happened to be UTF-8, so the search of files
	///     on disk missed a pattern copied from roslyn_read_file. The pass and the read are of one
	///     open handle, rewound between them: with two opens, a file replaced in between was read
	///     in the other file's encoding, or past a mark it did not have. A file that cannot be
	///     rewound (a pipe, a device) is read as <see cref="Utf8OrLegacy"/> without the pass.
	///     <paramref name="stop"/> is asked between the pass's chunks: it may throw on cancellation,
	///     and when it answers true the pass ends there, the encoding <see cref="Utf8OrLegacy"/>,
	///     so a caller with a deadline is not held by the pass. Shared like every read whose content
	///     comes out (<see cref="ReadSharing"/>).
	/// </summary>
	internal static TextLineReader OpenLines(string path, Func<bool>? stop = null)
	{
		var inner = OpenFile(path, FileOptions.SequentialScan, ReadSharing);
		
		try {
			
			if(inner.CanSeek && inner.Length > StreamLimit)
				
				throw new FileTooLargeException(path, StreamLimit);
			
			var (encoding, preamble) = inner.CanSeek ? StreamedEncodingOf(inner, stop) : (Utf8OrLegacy, 0);
			
			if(inner.CanSeek)
				inner.Seek(0, SeekOrigin.Begin);
			
			var stream = BoundedStream.Over(inner, path, StreamLimit);
			
			// The reader takes the mark off itself, once: it skips the preamble of the encoding it is
			// given whatever it is told about detecting one, and keeps this decoder when the preamble
			// matches (Utf8OrLegacy's is UTF-8's). Taken off here as well, a U+FEFF that begins the
			// text was taken for a second mark and lost. Where the pass found no mark (none there, or
			// a pass stopped before its first chunk), the reader still looks for one.
			return new(path, new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: preamble == 0));
		}
		catch {
			
			inner.Dispose();
			throw;
		}
	}

	/// <summary>
	///     The encoding <see cref="OpenLines"/> reads a file in, and the length of its mark, by
	///     <see cref="Decode"/>'s rule over one pass of its bytes from where <paramref name="stream"/>
	///     stands: a mark names it (UTF-8 behind one is read as <see cref="Utf8OrLegacy"/>, which
	///     reads a mixed file as Decode does); bytes that are no UTF-8 and not
	///     <see cref="MostlyUtf8"/> are the legacy code page; everything else is
	///     <see cref="Utf8OrLegacy"/>, UTF-8 for a file that is UTF-8 throughout. A NUL in the first
	///     chunk ends the pass: the reader's binary probe refuses such a file, and a large binary
	///     was scanned to the end to be skipped. Past <see cref="StreamLimit"/>, or when
	///     <paramref name="stop"/> answers true, the pass ends with <see cref="Utf8OrLegacy"/>. A
	///     double-byte code page is read as Latin-1, as its round trip is not tried here: a known limit.
	/// </summary>
	static (Encoding Encoding, int Preamble) StreamedEncodingOf(Stream stream, Func<bool>? stop)
	{
		// Rented: a search of files on disk opens thousands, and a buffer each was hundreds of
		// megabytes of garbage for the pass alone.
		var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
		
		try {
			
			return ScanEncoding(stream, stop, buffer);
		}
		finally {
			
			System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
		}
	}
	
	// The pass of StreamedEncodingOf, over a buffer of at least 64 KB.
	static (Encoding Encoding, int Preamble) ScanEncoding(Stream stream, Func<bool>? stop, byte[] buffer)
	{
		var held      = 0;
		var first     = true;
		var sequences = 0;
		var invalid   = 0;
		var total     = 0L;
		
		while(true) {
			
			if(stop?.Invoke() == true)
				
				return (Utf8OrLegacy, 0);
			
			var read  = stream.ReadAtLeast(buffer.AsSpan(held), buffer.Length - held, throwOnEndOfStream: false);
			var final = held + read < buffer.Length;
			var span  = buffer.AsSpan(0, held + read);
			
			if((total += read) > StreamLimit)
				
				return (Utf8OrLegacy, 0);
			
			if(first) {
				
				first = false;
				
				var marked = WrittenAs(span);
				var length = marked.GetPreamble().Length;
				
				if(length > 0)
					
					return (marked is UTF8Encoding ? Utf8OrLegacy : marked, length);
				
				if(span[..Math.Min(span.Length, 8192)].Contains((byte) 0))
					
					return (Utf8OrLegacy, 0);
			}
			
			while(!span.IsEmpty) {
				
				var status = Rune.DecodeFromUtf8(span, out _, out var consumed);
				
				// A sequence cut by the end of the buffer is decoded with the next one.
				if(status == System.Buffers.OperationStatus.NeedMoreData && !final)
					break;
				
				consumed = Math.Max(consumed, 1);
				
				if(status != System.Buffers.OperationStatus.Done)
					invalid += consumed;
				
				else if(consumed > 1)
					sequences++;
				
				span = span[consumed..];
			}
			
			if(final)
				break;
			
			span.CopyTo(buffer);
			held = span.Length;
		}
		
		if(invalid == 0 || sequences > invalid)
			
			return (Utf8OrLegacy, 0);
		
		return (LegacyCodePage.IsSingleByte ? LegacyCodePage : Encoding.Latin1, 0);
	}
	
	/// <summary>
	///     Opens <paramref name="path"/> for a read with no limit, shared like every other read
	///     here. Only for reads that are unbounded on purpose: a text document the workspace reads
	///     back from disk (Roslyn holds it whole anyway, so a limit would save nothing) and a hash,
	///     which streams and holds no copy. Everything else takes a limit.
	/// </summary>
	internal static FileStream OpenUnbounded(string path) => OpenFile(path, FileOptions.None, ReadSharing);
	
	/// <summary>
	///     Opens <paramref name="path"/> to count its lines (<c>roslyn_get_line_count</c>): an
	///     asynchronous read with <see cref="ObservingSharing"/>, so a log another program is
	///     still writing can be counted. Its own method, with no sharing parameter, so that
	///     <see cref="ObservingSharing"/> cannot spread to a read whose content comes out.
	///     No limit: the count streams through a fixed buffer and keeps nothing. The cost is that
	///     a file without an end — a link to a device that never stops producing bytes — keeps
	///     it counting until the call is given up; it was so before #230 and #349 as well.
	/// </summary>
	internal static FileStream OpenForCount(string path) => OpenFile(path, FileOptions.Asynchronous | FileOptions.SequentialScan, ObservingSharing);
	
	/// <summary>
	///     Reads <paramref name="path"/> whole as text, up to <paramref name="maxBytes"/>, for a file
	///     another program owns and rewrites while it runs: Claude Code's own config, which the hook
	///     reads for the key the server is configured under (#599). Taken with
	///     <see cref="ObservingSharing"/>, so the read never makes that program's write fail. Only for
	///     content that is parsed for a fact and thrown away, never written back, which is what keeps
	///     the rule of <see cref="ReadSharing"/>: a file caught half written gives a parse that fails,
	///     and the caller takes that as nothing read. Its own method, as <see cref="OpenForCount"/> is.
	/// </summary>
	internal static string ReadAllTextOfOther(string path, long maxBytes)
	{
		using var reader = new StreamReader(BoundedStream.Open(path, maxBytes, FileOptions.SequentialScan, ObservingSharing), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		
		return reader.ReadToEnd();
	}
	
	/// <summary>
	///     Parses <paramref name="path"/> as XML — a project or solution file — read with
	///     <see cref="DocumentLimit"/> and <see cref="ReadSharing"/>. <c>XDocument.Load(path)</c>
	///     has no limit and opens the file without sharing it for deleting, which blocks the
	///     atomic replace of a project file while it is held (#349).
	/// </summary>
	internal static System.Xml.Linq.XDocument LoadXml(string path) => LoadXml(path, System.Xml.Linq.LoadOptions.None);
	
	/// <summary><see cref="LoadXml(string)"/> with load options: line numbers, for a caller that names where an element is.</summary>
	internal static System.Xml.Linq.XDocument LoadXml(string path, System.Xml.Linq.LoadOptions options)
	{
		using var stream = OpenRead(path, DocumentLimit);
		
		return System.Xml.Linq.XDocument.Load(stream, options);
	}
	
	/// <summary>
	///     How every read in the server shares the file: with readers and deletes, not with
	///     writers (#349).
	///     <para>
	///         <see cref="FileShare.Delete"/> is what the server's own atomic replace needs: it
	///         renames a temp file over the target, and on Windows that rename fails against any
	///         open handle that does not share for deleting. A read in progress used to make the
	///         replace fail (it got through on the write retry). The read keeps the old content
	///         to its end.
	///     </para>
	///     <para>
	///         Writers are kept out on purpose. A read that shares for writing sees a file another
	///         program is saving in place half-done, and several readers write what they read
	///         back to disk — the watcher flush, the edit tools, a backup restored later — so a
	///         partial read becomes a cut-short file. Kept out, a writer that is mid-save makes
	///         the read fail instead, and one that tries to open the file during the read is
	///         refused (Windows does not make it wait), as it always was; the read takes
	///         milliseconds. Windows only: on Linux and macOS sharing is advisory, so there
	///         neither the conflicts nor this protection exist (#403).
	///     </para>
	///     <para>
	///         Sharing for deleting also lets someone else delete the file during a read. Where
	///         deletes are not POSIX-style (FAT, some network shares, Windows before 10 1903), the
	///         name stays taken until the read closes, so a delete-and-recreate can fail for those
	///         milliseconds. Accepted: without it the server's own replace fails instead.
	///     </para>
	///     A read that only counts can share with writers too: <see cref="ObservingSharing"/>.
	/// </summary>
	internal const FileShare ReadSharing = FileShare.Read | FileShare.Delete;
	
	/// <summary>
	///     How a read shares the file when nothing is ever built from what it reads — a count,
	///     not content: with readers, writers and deletes. <c>roslyn_get_line_count</c> uses it,
	///     so a log another program is still writing can be counted (see
	///     <see cref="OpenForCount"/>); a file caught mid-save gives a count that is out of date
	///     a moment later. <see cref="ReadAllTextOfOther"/> uses it for a config another program
	///     rewrites, read for a fact and never written back. Not for any read whose content
	///     comes out: <c>roslyn_read_file</c>'s output is copied into edits by the agent, so it
	///     is written back as surely as a workspace document, a backup or an edit's own read.
	///     Those use <see cref="ReadSharing"/>.
	/// </summary>
	internal const FileShare ObservingSharing = FileShare.ReadWrite | FileShare.Delete;
	
	/// <summary>
	///     Whether <paramref name="ex"/> is Windows refusing a read over another handle's hold on
	///     the file — another program's, or one of the server's own: ERROR_SHARING_VIOLATION (32)
	///     on the open — the file is open in a handle that does not share what this open asks
	///     for, so for a read here a writer, or a holder that shares nothing — or
	///     ERROR_LOCK_VIOLATION (33) on the read, over a locked byte range (a database, an Office
	///     document). Windows words both as "used by another process", whoever the holder is. Elsewhere sharing and locks are
	///     advisory, and the low bits of an HRESULT can be an errno that means something else
	///     (32 is EPIPE).
	/// </summary>
	internal static bool IsHeldByAnotherHandle(Exception ex) =>
		OperatingSystem.IsWindows() && ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33
	;
	
	static FileStream OpenFile(string path, FileOptions options, FileShare sharing)
	{
		return new(path, new FileStreamOptions {
			
			Mode    = FileMode.Open,
			Access  = FileAccess.Read,
			Share   = sharing,
			Options = options,
		});
	}
	
	/// <summary>
	///     The bytes of <paramref name="path"/>. A file with a length is read straight into an
	///     array of that length, so it is in memory once; one more byte is then asked for, which
	///     ends the read or shows the file grew. A file without one (a device, a pipe, a
	///     <c>/proc</c> file) and a file that grew are collected in a buffer and copied out.
	/// </summary>
	internal static byte[] ReadAllBytes(string path, long maxBytes)
	{
		using var stream = BoundedStream.Open(path, maxBytes, FileOptions.None, ReadSharing);
		using var rest   = new MemoryStream();
		
		if(stream.KnownLength is > 0 and var length) {
			
			var bytes = new byte[length];
			var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
			
			// Shorter than its length: the file shrank while it was read.
			if(count < bytes.Length)
				
				return bytes[..count];
			
			var next = stream.ReadByte();
			
			if(next < 0)
				
				return bytes;
			
			rest.Write(bytes);
			rest.WriteByte((byte) next);
		}
		
		stream.CopyTo(rest);
		
		return rest.ToArray();
	}
	
	internal static Task<byte[]> ReadAllBytesAsync(string path, long maxBytes) => ReadAllBytesAsync(path, maxBytes, CancellationToken.None);
	
	/// <inheritdoc cref="ReadAllBytes"/>
	internal static async Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken cancellationToken)
	{
		await using var stream = BoundedStream.Open(path, maxBytes, FileOptions.Asynchronous, ReadSharing);
		using var       rest   = new MemoryStream();
		
		if(stream.KnownLength is > 0 and var length) {
			
			var bytes = new byte[length];
			var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken);
			
			if(count < bytes.Length)
				
				return bytes[..count];
			
			var next = new byte[1];
			
			if(await stream.ReadAsync(next, cancellationToken) == 0)
				
				return bytes;
			
			rest.Write(bytes);
			rest.Write(next);
		}
		
		await stream.CopyToAsync(rest, cancellationToken);
		
		return rest.ToArray();
	}
	
	internal static string ReadAllText(string path, long maxBytes) => Decode(ReadAllBytes(path, maxBytes)).Text;
	
	/// <summary>
	///     A file's text and the encoding to write it back in, from one read, for an edit (#601):
	///     <see cref="Decode"/>'s answer for the file's bytes.
	/// </summary>
	internal static (string Text, Encoding Encoding) ReadForEdit(string path, long maxBytes) => ForEdit(path, Decode(ReadAllBytes(path, maxBytes)));
	
	/// <inheritdoc cref="ReadForEdit"/>
	internal static async Task<(string Text, Encoding Encoding)> ReadForEditAsync(string path, long maxBytes) => ForEdit(path, Decode(await ReadAllBytesAsync(path, maxBytes)));
	
	// A file of no one encoding cannot be written back as it was: an edit of it is refused.
	static (string Text, Encoding Encoding) ForEdit(string path, (string Text, Encoding? Encoding) decoded) =>
		(decoded.Text, decoded.Encoding ?? throw new MixedEncodingException(path))
	;
	
	/// <summary>
	///     The text of a file's bytes and the encoding it is written back in (#601), one rule for
	///     every read that decodes a whole file and every edit that writes one back:
	///     <list type="bullet">
	///         <item>a byte order mark names the encoding (UTF-8, UTF-16, UTF-32, either byte
	///         order), and the file is written back with the mark;</item>
	///         <item>bytes without a mark that are valid UTF-8 are UTF-8, written back without one;</item>
	///         <item>other bytes without a mark are a legacy code page, written back in it,
	///         without a mark:
	///         <see cref="LegacyCodePage"/> when its decoding gives back the same bytes, else
	///         Latin-1, which gives back any bytes;</item>
	///         <item>bytes that are UTF-8 in the main, with some that are no UTF-8
	///         (<see cref="MostlyUtf8"/>), are of no one encoding: read as <see cref="Utf8OrLegacy"/> reads them, a piece at a time, and of no
	///         encoding to write back in (null), so an edit of such a file is refused
	///         (<see cref="MixedEncodingException"/>). Read whole as a legacy code page, its UTF-8
	///         characters, line separators included, were mangled.</item>
	///     </list>
	///     Such files are common in older repositories. Read as UTF-8, every character outside
	///     ASCII became U+FFFD, and an edit wrote that back into lines it was not asked to touch;
	///     the edit tools wrote every file as UTF-8 without a mark, so an edit also took the mark off
	///     a file that had one and turned a UTF-16 file into UTF-8.
	/// </summary>
	internal static (string Text, Encoding? Encoding) Decode(byte[] bytes)
	{
		var encoding = WrittenAs(bytes);
		var preamble = encoding.GetPreamble().Length;
		
		// A UTF-8 mark over bytes that are not all UTF-8: a file saved with the mark, into which a
		// tool of another code page wrote a line. As mixed as one without the mark.
		if(preamble > 0 && encoding is UTF8Encoding && !System.Text.Unicode.Utf8.IsValid(bytes.AsSpan(preamble)))
			
			return (Utf8OrLegacy.GetString(bytes, preamble, bytes.Length - preamble), null);
		
		// A UTF-16 or UTF-32 mark over bytes that are not valid in it (a lone surrogate) decodes
		// them as U+FFFD, which an edit wrote back into a part of the file it did not touch: of no
		// one encoding either, read leniently and refused by an edit.
		if(preamble > 0 && encoding is not UTF8Encoding && !RoundTrips(encoding, bytes[preamble..]))
			
			return (encoding.GetString(bytes, preamble, bytes.Length - preamble), null);
		
		if(preamble > 0 || System.Text.Unicode.Utf8.IsValid(bytes))
			
			return (encoding.GetString(bytes, preamble, bytes.Length - preamble), encoding);
		
		// A double-byte code page (Shift-JIS, GBK, Big5, Korean) makes byte pairs that are valid
		// UTF-8 by chance, so a file of it would look mixed: its own round trip is tried first.
		if(!LegacyCodePage.IsSingleByte && RoundTrips(LegacyCodePage, bytes))
			
			return (LegacyCodePage.GetString(bytes), LegacyCodePage);
		
		if(MostlyUtf8(bytes))
			
			return (Utf8OrLegacy.GetString(bytes), null);
		
		var legacy = LegacyFor(bytes);
		
		return (legacy.GetString(bytes), legacy);
	}
	
	// Whether the bytes are UTF-8 in the main, with some that are not: more valid UTF-8 sequences
	// of more than one byte than bytes that are no UTF-8. A UTF-8 file into which a tool of
	// another code page wrote a line is so. A legacy file is not, though its byte pairs are
	// valid UTF-8 now and then by chance ('Рё' in Windows-1251 is D0 B8): one such pair made
	// a Cyrillic file look mixed, and every edit of it was refused.
	static bool MostlyUtf8(ReadOnlySpan<byte> bytes)
	{
		var sequences = 0;
		var invalid   = 0;
		
		while(!bytes.IsEmpty) {
			
			var status = Rune.DecodeFromUtf8(bytes, out _, out var consumed);
			
			consumed = Math.Max(consumed, 1);
			
			if(status != System.Buffers.OperationStatus.Done)
				invalid += consumed;
			
			else if(consumed > 1)
				sequences++;
			
			bytes = bytes[consumed..];
		}
		
		return sequences > invalid;
	}
	
	// The legacy code page when it gives the bytes back as they are, else Latin-1, which maps
	// every byte to a character and back: a file is never changed by being read and written.
	static Encoding LegacyFor(byte[] bytes) => RoundTrips(LegacyCodePage, bytes) ? LegacyCodePage : Encoding.Latin1;

	// Whether the bytes decode in the encoding to a text it encodes back into the same bytes.
	static bool RoundTrips(Encoding encoding, byte[] bytes) => encoding.GetBytes(encoding.GetString(bytes)).AsSpan().SequenceEqual(bytes);
	
	/// <summary>
	///     The code page a file without a mark that is not UTF-8 is read in: the system's ANSI code
	///     page on Windows, which the compiler and Roslyn's own reads take for such a file, else
	///     Windows-1252, the one such files most often are in. Never UTF-8, which is no legacy page.
	/// </summary>
	internal static readonly Encoding LegacyCodePage =
		CodePagesEncodingProvider.Instance.GetEncoding(0) is { CodePage: not 65001 } ansi
			? ansi
			: CodePagesEncodingProvider.Instance.GetEncoding(1252)!
	;
	
	/// <summary>
	///     UTF-8 for a read that decodes a file a piece at a time (<see cref="OpenLines"/>,
	///     <see cref="ReadLines"/>), which cannot know before its end whether the file is valid
	///     UTF-8: a byte that is not valid becomes its character in <see cref="LegacyCodePage"/>,
	///     not U+FFFD, so a line of a legacy file reads as <see cref="Decode"/> reads it.
	/// </summary>
	internal static readonly Encoding Utf8OrLegacy = Encoding.GetEncoding("utf-8", EncoderFallback.ReplacementFallback, new LegacyByteFallback());
	
	/// <summary>
	///     A file read into the workspace (a flush, an invalidation, an AdhocWorkspace's source): its
	///     bytes as <see cref="Decode"/> decodes them, so the workspace holds what the edit tools
	///     read and write. Read with the encoding the caller's text loader would have guessed, a
	///     legacy file an edit had just written came back into the workspace as U+FFFD.
	/// </summary>
	internal static Microsoft.CodeAnalysis.Text.SourceText TextOf(Stream stream)
	{
		using var buffer = new MemoryStream();
		
		stream.CopyTo(buffer);
		
		var (text, encoding) = Decode(buffer.ToArray());
		
		return Microsoft.CodeAnalysis.Text.SourceText.From(text, encoding ?? FileWriter.Utf8NoBom);
	}
	
	/// <summary>The encoding a byte order mark at the start of <paramref name="head"/> names, with the mark; UTF-8 without one where there is none.</summary>
	internal static Encoding WrittenAs(ReadOnlySpan<byte> head) => head switch {
		
		[0xEF, 0xBB, 0xBF, ..]       => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
		// Before UTF-16 little-endian, whose mark is the first half of this one.
		[0xFF, 0xFE, 0x00, 0x00, ..] => new UTF32Encoding(bigEndian: false, byteOrderMark: true),
		[0xFF, 0xFE, ..]             => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
		[0xFE, 0xFF, ..]             => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
		[0x00, 0x00, 0xFE, 0xFF, ..] => new UTF32Encoding(bigEndian: true, byteOrderMark: true),
		_                            => FileWriter.Utf8NoBom,
	};
	
	// One byte that is not valid UTF-8, decoded in the legacy code page.
	sealed class LegacyByteFallback : DecoderFallback
	{
		public override int MaxCharCount => 4;
		
		public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer();
		
		sealed class Buffer : DecoderFallbackBuffer
		{
			string chars = "";
			int    next;
			
			public override int Remaining => chars.Length - next;
			
			public override bool Fallback(byte[] bytesUnknown, int index)
			{
				// One run of bytes at a time: a double-byte code page's pair can be cut in two
				// here, so such a page is read as Latin-1, byte for byte. A known limit of the reads
				// a piece at a time; a whole-file read (Decode) reads it in its code page.
				chars = (LegacyCodePage.IsSingleByte ? LegacyCodePage : Encoding.Latin1).GetString(bytesUnknown);
				next  = 0;
				
				return chars.Length > 0;
			}
			
			public override char GetNextChar() => next < chars.Length ? chars[next++] : '\0';
			
			public override bool MovePrevious()
			{
				if(next == 0)
					return false;
				
				next--;
				
				return true;
			}
			
			public override void Reset()
			{
				chars = "";
				next  = 0;
			}
		}
	}
	

	internal static async Task<string> ReadAllTextAsync(string path, long maxBytes) => Decode(await ReadAllBytesAsync(path, maxBytes)).Text;
	
	internal static string[] ReadAllLines(string path, long maxBytes) => [..ReadLines(path, maxBytes)];
	
	/// <summary>
	///     The lines of <paramref name="path"/>, read as they are enumerated. The limit counts the
	///     whole file, so a file of one endless line ends in <see cref="FileTooLargeException"/>
	///     rather than an endless string. Like <see cref="File.ReadLines(string)"/>, the file is
	///     opened when enumeration starts.
	/// </summary>
	internal static IEnumerable<string> ReadLines(string path, long maxBytes)
	{
		using var reader = OpenText(path, maxBytes, FileOptions.SequentialScan);
		
		while(reader.ReadLine() is { } line)
			yield return line;
	}
	
	/// <summary>A limit as a reader would say it: <c>2 GB</c>, <c>64 MB</c>, <c>64 KB</c>, or bytes.</summary>
	internal static string Describe(long bytes) => bytes switch {
		
		>= 1024 * 1024 * 1024 when bytes % (1024 * 1024 * 1024) == 0 => $"{bytes / (1024 * 1024 * 1024)} GB",
		>= 1024 * 1024 when bytes % (1024 * 1024) == 0 => $"{bytes / (1024 * 1024)} MB",
		>= 1024        when bytes % 1024          == 0 => $"{bytes / 1024} KB",
		_                                              => $"{bytes} bytes",
	};
	
	static StreamReader OpenText(string path, long maxBytes, FileOptions options) =>
		new(BoundedStream.Open(path, maxBytes, options, ReadSharing), Utf8OrLegacy, detectEncodingFromByteOrderMarks: true)
	;
	
	/// <summary>
	///     A read-only, forward-only view of a file that counts what is read through it and throws
	///     <see cref="FileTooLargeException"/> as soon as the count passes the limit. Not seekable,
	///     so no reader can step around the count.
	/// </summary>
	sealed class BoundedStream : Stream
	{
		readonly FileStream inner;
		readonly string     path;
		readonly long       maxBytes;
		long                total;
		
		BoundedStream(FileStream inner, string path, long maxBytes)
		{
			this.inner    = inner;
			this.path     = path;
			this.maxBytes = maxBytes;
		}
		
		/// <summary>
		///     Opens the file and refuses it at once when its length is already known to be past the
		///     limit. A length of zero says nothing — a device or a <c>/proc</c> file reports it — so
		///     the count while reading stays the real check.
		/// </summary>
		internal static BoundedStream Open(string path, long maxBytes, FileOptions options, FileShare sharing)
		{
			// A read into one array: the limit has to be a length an array can have.
			ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, Array.MaxLength - 1L);
			
			return OpenStreaming(path, maxBytes, options, sharing);
		}
		
		/// <summary>A file already open, read from where it stands and counted from there.</summary>
		internal static BoundedStream Over(FileStream inner, string path, long maxBytes) => new(inner, path, maxBytes);
		
		/// <summary>
		///     <see cref="Open"/> for a reader that never holds the file whole, whose limit may
		///     therefore be past what an array can hold. <see cref="KnownLength"/> is not for
		///     such a stream.
		/// </summary>
		internal static BoundedStream OpenStreaming(string path, long maxBytes, FileOptions options, FileShare sharing)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
			
			var inner = OpenFile(path, options, sharing);
			
			try {
				
				if(inner.CanSeek && inner.Length > maxBytes)
					
					throw new FileTooLargeException(path, maxBytes);
				
				return new BoundedStream(inner, path, maxBytes);
			}
			catch {
				
				inner.Dispose();
				
				throw;
			}
		}
		
		/// <summary>
		///     The file's length when the stream has one, as an array length. Capped at the limit:
		///     <see cref="Open"/> checked the length, but the file can have grown since, and an array
		///     sized to that would be allocated before the count refuses the file. Null for a device
		///     or a pipe.
		/// </summary>
		internal int? KnownLength => inner.CanSeek ? (int) Math.Min(inner.Length, maxBytes) : null;
		
		public override bool CanRead  => true;
		public override bool CanSeek  => false;
		public override bool CanWrite => false;
		public override long Length   => throw new NotSupportedException();
		
		public override long Position {
			get => total;
			set => throw new NotSupportedException();
		}
		
		public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
		
		public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
		
		public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
			Count(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken))
		;
		
		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
			Count(await inner.ReadAsync(buffer, cancellationToken))
		;
		
		// Past the limit means the file holds more than the limit: a read returns only bytes that
		// are there.
		int Count(int read)
		{
			total += read;
			
			if(total > maxBytes)
				
				throw new FileTooLargeException(path, maxBytes);
			
			return read;
		}
		
		public override void Flush() { }
		
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		
		public override void SetLength(long value) => throw new NotSupportedException();
		
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		
		protected override void Dispose(bool disposing)
		{
			if(disposing)
				inner.Dispose();
			
			base.Dispose(disposing);
		}
		
		public override async ValueTask DisposeAsync()
		{
			await inner.DisposeAsync();
			await base.DisposeAsync();
		}
	}
}
