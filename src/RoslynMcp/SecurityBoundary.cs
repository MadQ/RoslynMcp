namespace RoslynMcp;

/// <summary>
///     Enforces filesystem access boundaries for a workspace.
///     All path validation normalizes with <see cref="Path.GetFullPath"/> before comparison
///     to prevent directory traversal via <c>..</c> components or alternate path representations.
///     A symbolic link inside a trusted root is followed when it leads to somewhere inside a trusted
///     root, and denied when it leads out — escape via symlink redirection is what this prevents.
/// </summary>
internal sealed partial class SecurityBoundary
{
	readonly string workspaceRoot;
	
	// What is trusted: the roots, and the single files outside them (#568), each under the path
	// the build names it by and under the one that leads to, with where it led when it was
	// trusted. Replaced whole by Adopt, at a load and at every reload, and never changed once
	// built: a check reads the field once and judges by that one generation.
	volatile Trust trusted;
	
	static readonly Dictionary<string, string> noFiles = new(0);
	
	// Directories whose content nobody authored: a file below one is not trusted by itself, where
	// the package folder of a repository lies beside the workspace root and not in the user's cache.
	static readonly string[] notAuthoredNames = ["bin", "obj", "packages", "node_modules", ".git", ".vs"];
	
	/// <summary>
	///     How two paths are compared everywhere in the server — for the boundary, for a project's identity,
	///     and for every set or dictionary keyed by path. Where names differ only in case, ignoring case
	///     would count <c>/work/ROOT/secrets</c> as inside <c>/work/root</c>: a way out for a link that points
	///     at it, or for a path that simply names it. Where the file system ignores case, the same file can
	///     arrive in either spelling. Which one holds is the file system's answer, per directory, not the
	///     platform's (#391): Windows directories can be made case-sensitive, and macOS volumes formatted so.
	///     Linux compares by ordinal: its names are case-sensitive, and a case-folding mount stays strict —
	///     a case variant there is refused, never let through.
	/// </summary>
	internal static readonly StringComparer PathComparer = OperatingSystem.IsLinux()
		? StringComparer.Ordinal
		: new FileSystemPathComparer()
	;
	
	/// <summary>
	///     How to find a path inside free text — a message, a log line — where <see cref="PathComparer"/> cannot
	///     be used: a search within a string has no two paths to put to the file system. Ordinal on Linux, as
	///     <see cref="PathComparer"/> is; elsewhere case-insensitive, the default of both file systems. Never a
	///     comparison of two paths: for those, <see cref="PathComparer"/>.
	/// </summary>
	internal static StringComparison PathInTextComparison => OperatingSystem.IsLinux()
		? StringComparison.Ordinal
		: StringComparison.OrdinalIgnoreCase
	;
	
	// Computed once at startup — SpecialFolder lookups involve platform invocation and filesystem access.
	static readonly string[] systemDirectories = BuildSystemDirectories()
	;
	
	
	/// <param name="workspaceRoot">The resolved root directory of the workspace (project or solution directory).</param>
	public SecurityBoundary(string workspaceRoot)
	{
		this.workspaceRoot = workspaceRoot;
		
		// With no project and no file: the root, and the repository it is in (#605).
		trusted = Plan([], [], static _ => true);
	}
	
	/// <summary>
	///     What <see cref="Plan"/> worked out: the trusted roots, the project directories that are not
	///     trusted, and the single files trusted outside the roots, keyed by each path that names one,
	///     with where it leads; and for each of those paths the directory it was judged below, the one
	///     it shares with a root, so that a later check judges it from the same place.
	/// </summary>
	internal sealed record Trust(string[] Roots, string[] Refused, Dictionary<string, string> Files, Dictionary<string, string> JudgedBelow)
	{
		/// <summary>The root of the git repository the workspace root is in, when it is a trusted root beside it (#605).</summary>
		public string? Repository { get; init; }
		
		/// <summary>The trusted files, each once, by where it leads.</summary>
		public IEnumerable<string> DistinctFiles => Files.Values.Distinct(PathComparer);
	}

	/// <summary>
	///     Makes the directory of each of <paramref name="projectFiles"/> a trusted root beside the
	///     workspace root, in place of the ones trusted before (#541). The projects are the ones the
	///     workspace has loaded: a solution may hold a project from outside its own directory, a shared
	///     library in a sibling repository, and the symbol tools read that project's code through Roslyn
	///     while the file tools refused the same path. One path, one answer.
	///     <para>
	///         What this does not open: loading a solution already runs its MSBuild targets, so the
	///         boundary is no defence against a hostile repository. It keeps an agent from wandering to
	///         a path nobody opened, and a project the user's solution loads is not that. A project file
	///         placed where its directory is far more than a project is still not trusted
	///         (<see cref="MayBeTrusted"/>), and those directories are returned for the log.
	///     </para>
	///     <para>
	///         <paramref name="usedFiles"/> are the files the build takes from anywhere: the documents
	///         of the workspace, and the props files above its projects. One that lies outside every
	///         root is trusted as that one file, never its directory, when it is the user's own
	///         (<see cref="Plan"/>, #568).
	///     </para>
	///     Called again after every reload with what the workspace then holds: a project or file that
	///     was added is trusted from then on, and one that is gone no longer is.
	/// </summary>
	public Trust TrustProjects(IEnumerable<string> projectFiles, IEnumerable<string> usedFiles, Func<string, bool> notOwn)
	{
		var plan = Plan(projectFiles, usedFiles, notOwn);
		
		Adopt(plan);
		
		return plan;
	}
	
	/// <summary>
	///     The first half of <see cref="TrustProjects"/>: what the boundary would trust with these
	///     projects and files. Looks at the file system (a link on the way to a directory or a file is
	///     followed) and changes nothing, so a reload works it out before it takes its lock and only
	///     hands the result to <see cref="Adopt"/> under it.
	///     <para>
	///         A file outside the roots is trusted when it and a trusted root lie below one directory
	///         that could itself be a root (<see cref="MayBeTrusted"/>): a source file linked in from
	///         a folder beside the project, the <c>Directory.Build.props</c> of the repository the
	///         workspace root is a part of. That is what tells the user's own files from the others a
	///         workspace holds as documents: a global config of the SDK and a source file a package
	///         adds share nothing with the workspace but a drive, or the home directory. Not for a file below a
	///         directory of build output or packages, and not for one reached through a link that
	///         leads out of every root.
	///     </para>
	///     <para>
	///         That rule knows nothing of where a toolchain is, and one can sit beside the workspace
	///         below an ordinary directory: the tools folder of a build agent, a package folder next
	///         to the repositories. So <paramref name="notOwn"/> says of a path that it is not the
	///         user's whatever it shares with the workspace (a file of the SDK, of a package, of a
	///         project's intermediate output), and such a file is not trusted. Asked only of a file
	///         that has passed everything else, as it is written and as it resolves.
	///     </para>
	///     <para>
	///         A file that is not there is not trusted: an item added to a project file names what it
	///         likes, and a path that names nothing would otherwise be a place to create a file in.
	///     </para>
	/// </summary>
	public Trust Plan(IEnumerable<string> projectFiles, IEnumerable<string> usedFiles, Func<string, bool> notOwn)
	{
		var roots   = new List<string> { workspaceRoot };
		var refused = new List<string>();
		
		// The checkout the workspace root is a part of is a root too (#605): the user opened that
		// repository, and git and an agent's own file tools take it as one, while the file beside
		// the solution's directory (a README, the agent's instructions) was refused here. It lies
		// above the workspace root, where a link is where the user put things (#330), so it is
		// judged as written. Before the projects: one inside the repository needs no root of its own.
		string? repository = null;
		
		if(GitWorktrees.RepositoryRootOf(workspaceRoot) is { } checkout && !PathComparer.Equals(checkout, workspaceRoot)) {
			
			if(MayBeTrusted(checkout))
				roots.Add(repository = checkout);
			else
				refused.Add(checkout);
		}
		
		foreach(var projectFile in projectFiles) {
			
			if(Path.GetDirectoryName(projectFile) is not { Length: > 0 } directory)
				continue;
			
			// Already inside a root, and by no link: a path below a link is judged by where it leads,
			// so a project reached through one that leads out of the root above it needs a root of
			// its own, in whatever order the projects come.
			if(roots.Exists(root => IsUnderDirectory(directory, root) && !HasLinkBelowRoot(directory, root)))
				continue;
			
			// Judged by where it leads from the root it lies below, which is then below a link, or
			// from what it shares with the workspace root: a link above that is where the user put
			// things, and one below it that cannot be read may lead anywhere (#570).
			var judgedBelow = roots.Find(root => IsUnderDirectory(directory, root)) ?? SharedDirectory(directory, workspaceRoot) ?? "";
			
			if(MayBeTrusted(directory, judgedBelow))
				roots.Add(directory);
			else if(!refused.Contains(directory, PathComparer))
				refused.Add(directory);
		}
		
		var files   = new Dictionary<string, string>(PathComparer);
		var seen    = new HashSet<string>(PathComparer);
		var anchors = BothForms([..roots]);
		var narrow  = new Dictionary<string, bool>(PathComparer);
		
		// Every project of a solution names the same props files and the SDK's same documents, and
		// whether a directory could be a root is asked of the file system.
		bool Narrow(string directory)
		{
			if(!narrow.TryGetValue(directory, out var answer))
				narrow[directory] = answer = MayBeTrusted(directory);
			
			return answer;
		}
		
		string? SharedWithARoot(string directory)
		{
			foreach(var anchor in anchors.AsSpan())
				if(SharedDirectory(directory, anchor) is { } shared && !IsBelowNotAuthored(directory, shared) && Narrow(shared))
					return shared;
			
			return null;
		}
		
		// Per directory, since a folder of linked files is many files in few directories: where it
		// leads, and whether a link lies on the way down to it from the directory it shares with a
		// root. Null for a directory nothing in is trusted.
		var places = new Dictionary<string, (string Resolved, bool Linked, string Shared)?>(PathComparer);
		var below  = new Dictionary<string, string>(PathComparer);
		
		(string Resolved, bool Linked, string Shared)? PlaceOf(string directory)
		{
			if(places.TryGetValue(directory, out var place))
				return place;
			
			if(SharedWithARoot(directory) is { } shared && ResolveLinks(directory, shared) is { } resolved)
				place = (resolved, HasLinkBelowRoot(directory, shared), shared);
			
			return places[directory] = place;
		}
		
		foreach(var usedFile in usedFiles) {
			
			string path;
			
			try {
				path = Path.GetFullPath(usedFile);
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) {
				continue;
			}
			
			// Inside a root, the roots answer for it, links included.
			if(!seen.Add(path) || roots.Exists(root => IsUnderDirectory(path, root)))
				continue;
			
			if(Path.GetDirectoryName(path) is not { Length: > 0 } directory || PlaceOf(directory) is not var (resolvedDirectory, linked, shared))
				continue;
			
			var resolved = Path.Combine(resolvedDirectory, Path.GetFileName(path));
			
			try {
				
				// The entry itself: one that is not there throws, and a link is seen as a link.
				var attributes = File.GetAttributes(path);
				
				if(attributes.HasFlag(FileAttributes.Directory))
					continue;
				
				if(attributes.HasFlag(FileAttributes.ReparsePoint)) {
					
					// The directory was judged on its own, from the shared one down.
					if(ResolveLinks(path, directory) is not { } led)
						continue;
					
					// Every reparse point counts, also one that is no link and leads to itself (a
					// file a sync client has not fetched yet). The resolution tells the two apart
					// (#570); nothing here is made to rest on that, at the price of such a file
					// outside every root not being trusted.
					resolved = led;
					linked   = true;
				}
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				continue;
			}
			
			// A link above the shared directory is where the user put things (#330). One on the way
			// down from it can lead anywhere, and is followed only into a root, as a link inside a
			// root is (#322).
			if(linked && !anchors.Any(anchor => IsUnderDirectory(resolved, anchor)))
				continue;
			
			if(notOwn(path) || !PathComparer.Equals(resolved, path) && notOwn(resolved))
				continue;
			
			files[path] = resolved;
			below[path] = shared;
			
			// Where it leads names the file too. That path has no link in it, and is judged from
			// where the shared directory leads: null for one that cannot be worked out, and the
			// path is then judged whole.
			if(files.TryAdd(resolved, resolved))
				below[resolved] = ResolveLinks(shared) ?? "";
		}
		
		return files.Count > 0
			? new([..roots], [..refused], files, below) { Repository = repository }
			: new([..roots], [..refused], noFiles, noFiles) { Repository = repository };
	}
	
	// The deepest directory that holds both the path and the directory, or null when they share none.
	static string? SharedDirectory(string path, string directory)
	{
		for(var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
			if(IsUnderDirectory(path, current))
				return current;
		
		return null;
	}

	// Whether the directory, or one on the way down to it from the shared one, has a name of
	// notAuthoredNames.
	static bool IsBelowNotAuthored(string directory, string shared)
	{
		if(directory.Length <= shared.Length)
			return false;
		
		var below = directory.AsSpan(shared.Length);
		
		foreach(var segment in below.Split(Path.DirectorySeparatorChar))
			foreach(var name in notAuthoredNames.AsSpan())
				if(below[segment].Equals(name, StringComparison.OrdinalIgnoreCase))
					return true;
		
		return false;
	}
	
	/// <summary>Takes what <see cref="Plan"/> worked out as trusted.</summary>
	public void Adopt(Trust plan) => trusted = plan;
	
	// Whether the path is one of the trusted files and still leads where it led when it was trusted:
	// a link put at that name since then, or pointed elsewhere, is not what was trusted.
	static string? TrustedFile(Trust trust, string normalized)
		=> trust.Files.Count > 0
		&& trust.Files.TryGetValue(normalized, out var led)
		&& ResolveLinks(normalized, trust.JudgedBelow.GetValueOrDefault(normalized, "")) is { } resolved
		&& PathComparer.Equals(resolved, led) ? resolved : null
	;
	
	/// <summary>
	///     Whether the directory of a loaded project may become a trusted root. Not where it is far
	///     more than a project (<see cref="IsNarrow"/>), judged for the directory as written and for
	///     where it leads: a root itself is never looked at for links, which is right for the root
	///     the user chose (#330) and would let a project directory that is a link to the home directory
	///     pass. A directory whose links cannot be followed is not trusted, and neither is one
	///     with a link below <paramref name="judgedBelow"/> whose target cannot be read (#570):
	///     kept as written, it led to itself, was a root, and everything below a root is allowed
	///     without a further look.
	/// </summary>
	static bool MayBeTrusted(string directory, string judgedBelow)
		=> IsNarrow(directory)
		&& ResolveLinks(directory, judgedBelow) is { } resolved
		&& (PathComparer.Equals(resolved, directory) || IsNarrow(resolved))
	;
	
	/// <summary>
	///     <see cref="MayBeTrusted(string, string)"/> for a directory that is trusted as it is
	///     written: one above a root, which is asked only whether it is far more than a project.
	/// </summary>
	internal static bool MayBeTrusted(string directory)
		=> IsNarrow(directory)
		&& ResolveLinks(directory) is { } resolved
		&& (PathComparer.Equals(resolved, directory) || IsNarrow(resolved))
	;
	
	// Not a drive root or below a system directory, which no workspace may be opened on either; not
	// the user's home directory or one above it, the rule the default workspace has (#295); and not
	// a directory that holds a system directory, which the first rule alone lets through: a project
	// file directly in the roaming application data would make the credential stores below it part
	// of a root.
	static bool IsNarrow(string directory)
	{
		if(IsDriveRoot(directory))
			
			return false;
		
		foreach(var home in homeForms.AsSpan())
			if(IsUnderDirectory(home, directory))
				return false;
		
		foreach(var system in systemForms.AsSpan())
			if(IsUnderDirectory(directory, system) || IsUnderDirectory(system, directory))
				return false;
		
		return true;
	}
	
	static readonly string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
	
	// The home and system directories as the platform names them and as they resolve. A project
	// directory is judged in both forms, so what it is compared with has to be in both too: on
	// macOS /etc is a link to /private/etc, and a home directory can lie behind a linked /home,
	// where a directory that leads there resolved to a path equal to neither name.
	static readonly string[] homeForms   = BothForms(homeDirectory.Length > 0 ? [homeDirectory] : []);
	static readonly string[] systemForms = BothForms(systemDirectories);
	
	static string[] BothForms(string[] directories)
		=> [..directories.Concat(directories.Select(ResolveLinks).OfType<string>()).Distinct(PathComparer)];
	
	/// <summary>
	///     Returns true if <paramref name="requestedPath"/> is accessible within this workspace's
	///     trusted roots. Normalizes the path with <see cref="Path.GetFullPath"/>. A path that
	///     passes through a symbolic link inside a trusted root is allowed when the link leads to
	///     somewhere inside a trusted root, and denied when it leads out. Beside the roots, the single
	///     files trusted outside them are allowed (#568): a document the workspace holds from outside
	///     every root, and the nearest <c>Directory.Build.*</c> / <c>Directory.Packages.props</c> above
	///     each project, matched by their own path and never by their directory.
	/// </summary>
	public bool IsPathAllowed(string requestedPath)
	{
		string normalized;
		
		try {
			normalized = Path.GetFullPath(requestedPath);
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) {
			
			return false;
		}
		
		var trust = trusted;
		
		foreach(var root in trust.Roots.AsSpan()) {
			
			if(!IsUnderDirectory(normalized, root))
				continue;
			
			// The common case, and the cheap one: no link on the way, nothing to resolve.
			if(!HasLinkBelowRoot(normalized, root) || ResolvesInsideARoot(trust.Roots, normalized, root))
				
				return true;
		}
		
		return TrustedFile(trust, normalized) is not null;
	}
	
	/// <summary>
	///     Whether <paramref name="path"/>, with every symbolic link in it followed, is still
	///     inside one of the trusted roots — compared against the roots' own resolved locations,
	///     because a root can itself sit under a link (#330).
	///     <para>
	///         A link inside a workspace is ordinary: a shared folder linked into two projects, a
	///         file linked from another directory of the same repository. It is followed as long
	///         as it stays in the workspace (#322). What the boundary exists to stop is a link
	///         that leads out — <c>secrets -> /home/user/.ssh</c> — and that one still resolves to
	///         a path under no root. A link that cannot be resolved (a loop, an unreadable
	///         directory) is treated as leading out.
	///     </para>
	/// </summary>
	static bool ResolvesInsideARoot(string[] roots, string path, string root)
		=> ResolveLinks(path, root) is { } resolved && IsInsideAResolvedRoot(roots, resolved)
	;
	
	// Whether a path that has already been resolved is inside a trusted root, the root's own
	// location resolved the same way.
	static bool IsInsideAResolvedRoot(string[] roots, string resolved)
	{
		foreach(var root in roots.AsSpan())
			if(ResolveLinks(root) is { } resolvedRoot && IsUnderDirectory(resolved, resolvedRoot))
				
				return true;
		
		// On Windows a place has more spellings than its links account for (#335): a root on a
		// substituted or mapped drive (Q:\ws for J:\real\ws) is no link and stays as written,
		// while a junction inside it names its target on the real drive, and an 8.3 short name
		// is another spelling again. Such a path was under no root as text, and every file
		// behind a link inside the workspace was refused. So before a refusal the system is
		// asked where both really are. Only then: it costs an open per root, and the answer
		// above is yes for every path without such a spelling. Elsewhere a path with its
		// links followed is the real one already.
		if(!OperatingSystem.IsWindows() || FinalForm(resolved) is not { } final)
			
			return false;
		
		foreach(var root in roots.AsSpan())
			if(FileIdentity.FinalPath(root) is { } finalRoot && IsUnderDirectory(final, finalRoot))
				
				return true;
		
		return false;
	}
	
	// The system's final path of a path whose end may not exist yet, a file about to be created:
	// that of the deepest directory that exists, and the names below it as written, which name
	// nothing and so lead nowhere else. Null when a part that exists cannot be opened.
	internal static string? FinalForm(string path)
	{
		var existing = path;
		
		while(existing.Length > 0) {
			
			if(FileIdentity.FinalPath(existing) is { } final)
				
				return existing.Length == path.Length ? final
					: Path.Join(final, path[existing.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
			
			// Only a part that is not there is taken as written. One that is there and cannot be
			// opened may be a link, and where it leads is then not known.
			try {
				
				File.GetAttributes(existing);
				
				return null;
			}
			catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) { }
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				
				return null;
			}
			
			if(Path.GetDirectoryName(existing) is not { Length: > 0 } parent || parent.Length >= existing.Length)
				break;
			
			existing = parent;
		}
		
		return null;
	}
	
	/// <summary>
	///     Where <paramref name="requestedPath"/> really is — every symbolic link along it
	///     followed — when that place is inside a trusted root or is one of the single files trusted
	///     outside the roots (#568); null when it is not, or when it cannot be worked out.
	///     <para>
	///         For a caller that goes on to write: <see cref="IsPathAllowed"/> answers yes or no
	///         about a path that still has its links in it, and a link can be pointed somewhere
	///         else between the answer and the write. The path returned here has no links left,
	///         and it is the very path the answer was given for — write to it, and the two
	///         cannot come apart (#334).
	///     </para>
	///     <para>
	///         One path comes back as it was written: a path with no link below its root, where
	///         the root lies below a link that cannot be worked out. The links above a root are
	///         where the user put the workspace (#330) and are not judged, so such a path is
	///         allowed, and nothing below the root leads it anywhere else.
	///     </para>
	/// </summary>
	public string? ResolveAllowed(string requestedPath)
	{
		string normalized;
		
		try {
			normalized = Path.GetFullPath(requestedPath);
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) {
			
			return null;
		}
		
		// The same first condition as IsPathAllowed: the path as written is under a root. Only
		// then does where it leads matter. Every root the path is under is asked, as there, so
		// that the answer here is null exactly where the answer there is no, and a caller can
		// take this one resolution for the check and for the write (#583). Stopping at the first
		// root refused a path that only a second root allows.
		var trust = trusted;
		
		foreach(var root in trust.Roots.AsSpan()) {
			
			if(!IsUnderDirectory(normalized, root))
				continue;
			
			if(ResolveLinks(normalized, root) is { } resolved && IsInsideAResolvedRoot(trust.Roots, resolved))
				
				return resolved;
			
			// A path with no link below its root is allowed there without a look at what lies
			// above the root, and a root below a link that cannot be worked out (a target with
			// '..' after a name, a chain too long) resolves to nothing. Such a path is the place
			// itself: nothing below the root leads anywhere else.
			if(!HasLinkBelowRoot(normalized, root))
				
				return normalized;
		}
		
		return TrustedFile(trust, normalized);
	}
	
	/// <summary>
	///     Whether <paramref name="path"/>, as written, lies under one of the trusted roots. Says
	///     nothing about where it leads: it tells a file that is trusted by itself (#568), which
	///     lies under none, from a path below a root.
	/// </summary>
	public bool IsUnderARoot(string path)
	{
		string normalized;
		
		// Normalized as IsPathAllowed and ResolveAllowed normalize, so that the three answer for
		// one spelling of a path.
		try {
			normalized = Path.GetFullPath(path);
		}
		catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) {
			
			return false;
		}
		
		foreach(var root in trusted.Roots.AsSpan())
			if(IsUnderDirectory(normalized, root))
				
				return true;
		
		return false;
	}
	
	/// <summary>
	///     <paramref name="fullPath"/> with every symbolic link or junction along it replaced by
	///     what it points at, or null when that cannot be worked out — a chain that loops, an
	///     unreadable directory, a link target with a <c>..</c> after a name. A part of the path
	///     that does not exist yet is kept as written: a file about to be created has no links
	///     to follow. So is an entry whose link target cannot be read: this is the form for a
	///     place that is trusted as it is written, a root or a directory above one.
	/// </summary>
	internal static string? ResolveLinks(string fullPath) => ResolveLinksPast(fullPath, strictBelow: null);
	
	/// <summary>
	///     <see cref="ResolveLinks(string)"/> for a path whose trust rests on where it leads below
	///     <paramref name="strictBelow"/>, a root or the directory a trusted file shares with one.
	///     From there down a link whose target cannot be read makes the path one that cannot be
	///     worked out (#570, <see cref="LinkTargetOf"/>). Up to that directory nothing changes: a
	///     link there is where the user put the workspace (#330), and a workspace below a junction
	///     the account cannot open must not lose every write over it. A path that is not below the
	///     directory is judged from its first part.
	/// </summary>
	internal static string? ResolveLinks(string fullPath, string strictBelow) => ResolveLinksPast(fullPath, strictBelow);
	
	// The parts of a path below its drive or share, counted as TryPushSegments splits them.
	static int SegmentCount(string fullPath)
		=> fullPath[(Path.GetPathRoot(fullPath) ?? "").Length..]
			.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
			.Length
	;
	
	// The resolution itself, for both forms: with no directory to be strict below, the whole path
	// is trusted as written.
	static string? ResolveLinksPast(string fullPath, string? strictBelow)
	{
		// The parts of the path that are trusted as written: those of the directory, where the path
		// lies below it.
		var lenientSegments = strictBelow is null                    ? int.MaxValue
			: IsUnderDirectory(fullPath, strictBelow)                ? SegmentCount(strictBelow)
			: 0;
		
		try {
			
			// The path is walked one component at a time, a link replaced by its own target
			// the moment it is met, so that ".." is only ever applied to a place that has
			// been resolved. Asking for a link's final target and tidying the result as text
			// gets ".." wrong — in "d/../x" with d a link out of the workspace, ".." is the
			// parent of where d leads, not of where d sits — and that mistake reported a path
			// outside the workspace as one inside it.
			var pathRoot = Path.GetPathRoot(fullPath) ?? "";
			var pending  = new Stack<string>();
			var current  = pathRoot;
			var hops     = 0;
			
			if(!TryPushSegments(pending, fullPath[pathRoot.Length..]))
				
				return null;
			
			// The parts of the path as written lie at the bottom of the stack, and what a link
			// leads to is put on top and is used up before the next of them. So the first time
			// fewer are left than the path has below its lenient start, that start is behind, and
			// everything from there on is below it, also what a link there leads to.
			var strictWhenBelow = lenientSegments == int.MaxValue ? -1 : pending.Count - lenientSegments;
			var strict          = false;
			
			// The directory as this walk has it, once its parts are behind: every link above it
			// that could be read is followed, and one that could not is kept as written. On macOS
			// that is another path than the directory as written for every workspace below the
			// temp directory, since /var is a link to /private/var.
			string? walkedBelow = null;
			
			while(pending.TryPop(out var segment)) {
				
				if(!strict && pending.Count < strictWhenBelow) {
					
					strict        = true;
					walkedBelow ??= lenientSegments > 0 ? current : null;
				}
				
				if(segment == ".")
					continue;
				
				if(segment == "..") {
					
					// Everything in current has been resolved, so its parent is its real parent.
					current = Path.GetDirectoryName(current) ?? current;
					
					continue;
				}
				
				var candidate = Path.Combine(current, segment);
				
				// Null for everything that is not a link, and for what does not exist: a part of
				// the path that is still to be created is kept as written. Where the path is judged
				// by where it leads, a link whose target cannot be read throws, and the path is
				// one that cannot be worked out (#570).
				if(LinkTargetAt(candidate, strict) is not { } target) {
					
					current = candidate;
					
					continue;
				}
				
				// The cap is what ends a chain of links that loops.
				if(++hops > 40)
					
					return null;
				
				// A link below the directory whose target is written through that directory: the
				// walk starts over at the drive, and the parts of the directory are met again. They
				// are the very parts the path was trusted by as written, so they are again, and
				// only what follows them is judged. Without this a link inside a workspace below
				// an unreadable link was refused whenever its target named the workspace in full.
				// Only for a link that itself lies below the directory as written. A target that
				// starts with ".." is applied to the path so far, and where that still holds an
				// unreadable link kept as written, the parent reached is not the real one: the walk
				// can then stand outside, at a link somebody put there that names the directory,
				// while the system opened another place. From there the way back is the strict one.
				// The path so far is not below the directory as written where a readable link lies
				// above the unreadable one, since that link has been followed (#586: on macOS every
				// such workspace below the temp directory, and such a link was refused there). So
				// the link may also lie below the directory as this walk has it, the path every
				// strict check below the directory is made on already: a walk that left through
				// ".." is below neither, and cannot come back to either without meeting the
				// unreadable link the strict way. A target written in that form is trusted for its
				// parts likewise.
				var trustedParts = !strict || lenientSegments <= 0 || !Path.IsPathFullyQualified(target)
					|| !(IsUnderDirectory(candidate, strictBelow!) || walkedBelow is not null && IsUnderDirectory(candidate, walkedBelow)) ? 0
					: IsUnderDirectory(target, strictBelow!)                              ? lenientSegments
					: walkedBelow is not null && IsUnderDirectory(target, walkedBelow) ? SegmentCount(walkedBelow)
					: 0;
				
				var throughLenient = trustedParts > 0;
				
				if(Path.IsPathFullyQualified(target)) {
					
					var targetRoot = Path.GetPathRoot(target) ?? "";
					
					current = targetRoot;
					target  = target[targetRoot.Length..];
				}
				else if(Path.IsPathRooted(target))
					current = Path.GetPathRoot(current) ?? current;
				
				// A relative target continues from the directory that holds the link, which is
				// current as it stands.
				if(!TryPushSegments(pending, target))
					
					return null;
				
				if(throughLenient) {
					
					// The target's parts are on top now, the directory's first.
					strict          = false;
					strictWhenBelow = pending.Count - trustedParts;
				}
			}
			
			return current;
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
		
		return null;
	}
	
	// Queues the segments of a path or link target, last segment first so that the first one is
	// the next to be popped. False for a ".." that comes after a name, as in "d/../x": where
	// that leads depends on whether d is a link and on whether the system applies ".." to the
	// text or to the place d leads to — Unix does the latter, Windows the former. Nothing is
	// lost by refusing to guess. Leading ".." segments are fine: they start from the directory
	// that holds the link, which is already resolved.
	static bool TryPushSegments(Stack<string> pending, string path)
	{
		var segments = path.Split(
			[Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
			StringSplitOptions.RemoveEmptyEntries);
		
		var nameSeen = false;
		
		foreach(var segment in segments.AsSpan()) {
			
			if(segment == "..") {
				
				if(nameSeen)
					
					return false;
			}
			else if(segment != ".")
				nameSeen = true;
		}
		
		for(var i = segments.Length - 1; i >= 0; i--)
			pending.Push(segments[i]);
		
		return true;
	}
	
	/// <summary>
	///     Whether <paramref name="path"/> passes through a symbolic link or junction somewhere
	///     below <paramref name="root"/>, the path's own last component included. Such a link can
	///     point anywhere, so the path has to be resolved before it can be trusted.
	///     <para>
	///         The root itself and the directories above it are deliberately not checked. They are
	///         where the user put the workspace: a link among them moves the whole workspace, it
	///         is not a way out of it. Checking the entire chain denied every file of a workspace
	///         that merely lives under a link — which on macOS is every workspace under the temp
	///         directory, since <c>/var</c> is a link to <c>/private/var</c> (#330).
	///     </para>
	/// </summary>
	internal static bool HasLinkBelowRoot(string path, string root)
	{
		var rootLength = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length;
		
		try {
			
			var current = path;
			
			// Strictly longer than the root: the walk stops when it reaches the root itself.
			while(current.Length > rootLength) {
				
				if(IsLink(current))
					
					return true;
				
				var parent = Path.GetDirectoryName(current);
				
				if(parent is null || parent.Length >= current.Length)
					break;
				
				current = parent;
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
			
			// A component that cannot be examined may be a link. Saying so sends the path
			// through resolution instead of letting it pass unlooked-at.
			return true;
		}
		
		return false;
	}
	
	// ERROR_INVALID_NAME as an HRESULT: what Windows answers for a name with a character it does
	// not take. Elsewhere no name is refused for its characters, and the value is never seen.
	const int InvalidNameError = unchecked((int) 0x8007007B);
	
	/// <summary>
	///     The target the link at <paramref name="path"/> names, as the link has it; null when the
	///     entry is no link or does not exist.
	///     <para>
	///         With <paramref name="strict"/>, throws for a link whose target cannot be read
	///         (<see cref="LinkTargetOf"/>, #570) and for an entry that cannot be asked what it is:
	///         one the account may not look at, a device or a share that fails. Without it the entry
	///         is asked the plain way, to which all of these are no link: the answer for a directory
	///         above the workspace, which an account may be able to pass through and nothing more.
	///     </para>
	/// </summary>
	/// <exception cref="IOException">With <paramref name="strict"/>: the entry is a link whose target cannot be read, or it cannot be asked what it is.</exception>
	/// <exception cref="UnauthorizedAccessException">With <paramref name="strict"/>: reading the entry or its target is denied.</exception>
	static string? LinkTargetAt(string path, bool strict)
	{
		FileAttributes attributes;
		
		try {
			attributes = File.GetAttributes(path);
		}
		catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) {
			
			return null;
		}
		catch(IOException ex) when(ex.HResult == InvalidNameError) {
			
			// A name the system does not take ("Foo?.cs") is no entry, so no link: the path is
			// kept, and what is done with it fails with the system's own words for it, where a
			// refusal by the boundary would say the path lies outside the workspace.
			return null;
		}
		catch(Exception ex) when((ex is IOException or UnauthorizedAccessException) && !strict) {
			
			// An entry that cannot be asked what it is. Asked the plain way, as every entry was
			// before #570. Where the path is judged by where it leads, it is not taken for no
			// link: what cannot be asked is not known to be none.
			return (Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo) new FileInfo(path)).LinkTarget;
		}
		
		if(!attributes.HasFlag(FileAttributes.ReparsePoint))
			
			return null;
		
		FileSystemInfo entry = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(path) : new FileInfo(path);
		
		return strict ? LinkTargetOf(entry) : entry.LinkTarget;
	}
	
	/// <summary>
	///     The target the link <paramref name="reparsePoint"/> names, as the link has it; null when
	///     the reparse point is no link.
	///     <para>
	///         Throws for a link whose target cannot be read (#570). <c>LinkTarget</c> is null for
	///         that one as for an entry that is no link: on Windows a junction whose own
	///         access-control entries deny opening it still reports its attributes and is still
	///         traversed, so a path through it was taken for one that leads to itself and passed the
	///         boundary, wherever the junction led. A reparse point is not always a link (a folder of
	///         a sync client is one), so the attribute alone cannot refuse it: the system is asked in
	///         the way that fails for an unreadable link and answers null for what is no link.
	///     </para>
	/// </summary>
	/// <exception cref="IOException">The entry is a link and its target cannot be read.</exception>
	/// <exception cref="UnauthorizedAccessException">The entry is a link and reading its target is denied.</exception>
	internal static string? LinkTargetOf(FileSystemInfo reparsePoint)
	{
		// This question first: in a synced folder every directory is a reparse point and no link,
		// and is then asked once.
		if(reparsePoint.ResolveLinkTarget(returnFinalTarget: false) is null)
			
			return null;
		
		// What that answer holds is the target made into a full path. The target as the link has it
		// is what the resolution needs, and a link that can no longer be read by now is not taken
		// for an entry that leads to itself.
		return reparsePoint.LinkTarget ?? throw new IOException($"The target of the link '{reparsePoint.FullName}' could not be read.");
	}
	
	// Asks the entry itself and never what it points at, so a link whose target does not exist
	// is still a link: a write through it would create that target, wherever it is. A path
	// that does not exist is not a link — a file about to be created.
	static bool IsLink(string path)
	{
		try {
			return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
		}
		catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException) {
			
			return false;
		}
	}
	
	/// <summary>
	///     Returns true if <paramref name="fullPath"/> is a drive root or known system directory
	///     that must not be opened as a project. Used by <see cref="WorkspaceManager.ResolveProjectPath"/>
	///     before workspace creation to prevent arbitrary directory scanning.
	/// </summary>
	internal static bool IsDangerousProjectPath(string fullPath)
	{
		if(IsDriveRoot(fullPath))
			
			return true;
		
		foreach(var dir in systemDirectories.AsSpan()) {
			
			if(IsUnderDirectory(fullPath, dir))
				
				return true;
		}
		
		return false;
	}
	
	/// <summary>
	///     Returns true if <paramref name="path"/> is contained within <paramref name="root"/>,
	///     including the root directory itself. Uses separator-aware comparison to prevent prefix
	///     collisions (e.g. root <c>D:\Foo</c> incorrectly matching <c>D:\FooBar\file.cs</c>).
	/// </summary>
	internal static bool IsUnderDirectory(string path, string root)
	{
		if(string.IsNullOrEmpty(root))
			
			return false;
		
		var rootNorm = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		
		if(PathComparer.Equals(path, rootNorm))
			
			return true;
		
		// Either separator style ends the root, for cross-platform compatibility.
		
		return path.Length > rootNorm.Length
			&& path[rootNorm.Length] is var next && (next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar)
			&& StartsWithPath(path, rootNorm);
	}
	
	/// <summary>
	///     Whether the start of <paramref name="path"/> names <paramref name="prefix"/> under
	///     <see cref="PathComparer"/>. Says nothing about where the prefix ends: the caller checks that a
	///     separator follows it. Allocates only for a prefix that matches in another case.
	/// </summary>
	internal static bool StartsWithPath(string path, ReadOnlySpan<char> prefix)
		=> path.AsSpan().StartsWith(prefix, StringComparison.Ordinal)
		|| path.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && PathComparer.Equals(path[..prefix.Length], prefix.ToString())
	;
	
	static bool IsDriveRoot(string fullPath)
	{
		var root = Path.GetPathRoot(fullPath);
		
		if(root is null)
			
			return false;
		
		// Strip trailing separators on both sides for consistent comparison.
		var normalizedFull = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
		;
		var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		
		return PathComparer.Equals(normalizedFull, normalizedRoot);
	}
	
	static string[] BuildSystemDirectories()
	{
		var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		
		if(OperatingSystem.IsWindows()) {
			
			AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
			AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.System));
			AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
		}
		else {
			
			dirs.Add("/etc");
			dirs.Add("/sys");
			dirs.Add("/proc");
			dirs.Add("/dev");
			dirs.Add("/bin");
			dirs.Add("/sbin");
			dirs.Add("/boot");
		}
		
		// User-sensitive directories common to both platforms.
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
		;
		
		if(!string.IsNullOrEmpty(home)) {
			
			AddIfNotEmpty(dirs, Path.Combine(home, ".ssh"));
			AddIfNotEmpty(dirs, Path.Combine(home, ".gnupg"));
			
			if(OperatingSystem.IsWindows()) {
				
				var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
				
				if(!string.IsNullOrEmpty(appData)) {
					
					AddIfNotEmpty(dirs, Path.Combine(appData, "Microsoft", "Credentials"));
					AddIfNotEmpty(dirs, Path.Combine(appData, "Microsoft", "Protect"));
				}
			}
		}
		
		return [..dirs];
	}
	
	static void AddIfNotEmpty(HashSet<string> set, string value)
	{
		if(!string.IsNullOrEmpty(value))
			set.Add(value);
	}
}
