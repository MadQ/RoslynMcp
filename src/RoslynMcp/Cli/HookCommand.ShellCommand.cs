using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoslynMcp.Cli;

static partial class HookCommand
{
	/// <summary>
	///     The hint for a command an agent runs in the shell (#553): a <c>grep</c> over C# files, a
	///     <c>sed -i</c> of a project file, a <c>dotnet build</c>. The hook used to see the built-in
	///     file tools only, and in a session with it installed the searching, the reading and a
	///     version bump in three project files all went through the shell, unseen.
	///     <para>
	///         Silent when in doubt. A command gets a hint only when its program is one of the
	///         families below and an argument names a C# file, an MSBuild file or a glob of them;
	///         <c>dotnet build</c>, <c>restore</c>, <c>clean</c> and <c>test</c> need none. A <c>grep</c> over a
	///         log, a <c>sed</c> in a build script and <c>git commit -m "… Foo.cs"</c> get nothing.
	///         The command line is split as the shell splits it, with that shell's quoting, into
	///         pipelines and their stages. Nothing is run or expanded.
	///     </para>
	///     <para>
	///         Where the command is plain, the hint carries the call that does the same, such as
	///         <c>roslyn_search_files(pattern: "Foo", filePattern: "*.cs")</c>. Plain is a list,
	///         not a rule with exceptions: a search that recurses from the current directory over
	///         name globs, never one handed its files down a pipe; one file read
	///         whole or by its first lines; a listing by one name glob from one directory; each
	///         with only the options the program's entry in <c>plain</c> names, and a search pattern
	///         only when it means the same as a .NET regular expression. Anything else gets the
	///         hint without a call. In review, every shape an exception missed was a call that did
	///         something other than the command.
	///     </para>
	/// </summary>
	static class ShellCommand
	{
		[Flags]
		internal enum Kinds { None = 0, CSharp = 1, Project = 2 }
		
		// Ordered by how much a hint for it is worth, which picks the one hint of a pipeline: a
		// listing piped into a search is a search, a read piped into an edit is an edit.
		enum Family { None, List, Read, Search, Edit, Build, Restore, Clean, Test, Pack, Package, PackageList, Property }
		
		// What the value of an option is to the hint. Unplain: the option changes what the command
		// shows in a way no call says (tail's last lines), so the hint goes without one.
		enum Role { Skip, Pattern, PatternFile, File, Type, Extension, Lines, Library, Unplain }
		
		// How a program's options are written: getopt (-abc, -e value, --long=value), PowerShell
		// (-Name value, -Name:value), Windows (/I, /C:value), and find's predicates.
		enum Style { Posix, PowerShell, Slash, Find }
		
		// The regular expression language a search program reads its pattern in.
		enum Dialect { None, Basic, Extended, Perl, DotNet, Findstr, Literal }
		
		sealed record Tool(Family Family, Style Style, Dialect Dialect, bool PatternFirst, bool CaseSensitive, Dictionary<string, Role> Options, string? OptionalAttached = null);
		
		sealed class Stage(Tool tool, string name, string shown)
		{
			public Tool   Tool  { get; } = tool;
			public string Name  { get; } = name;
			public string Shown { get; } = shown;
			
			public Family  Family = tool.Family;
			public Kinds   Kinds;
			public string? Pattern;
			public bool    PatternGiven;   // by an option, so the first argument is no pattern
			public bool    PatternUnknown; // several, or read from a file
			public int?    Lines;          // head -n, Get-Content -TotalCount
			public string? Directory;      // where a listing starts
			public bool    RootNamed;      // a listing named the current directory as where it starts
			public string? Glob;           // from a file type or an extension option (rg -t cs, fd -e cs)
			public string? ListName;       // find -name
			public bool    Fed;            // run by xargs or find -exec: its files come from the stage before
			public bool    Inherited;      // took its files from the stages before it
			public Stage?  Exec;           // the command find -exec runs
			public bool    NamedOther;     // named a file or directory of another kind, which no call can carry
			public bool    PositionalFile; // named a file or glob as an argument, which the shell expands where it is
			public bool    Unplain;        // the call would not do what the command does
			public bool    Last;           // the last stage of its pipeline: nothing cuts its output down
			
			// Every option the command was given, switches and options with a value alike.
			public readonly HashSet<string> Flags   = new(StringComparer.Ordinal);
			public readonly List<string>    Targets = [];
			
			// The files and directories of another kind it named: where a search or a listing looks.
			public readonly List<string>    Others  = [];
		}
		
		internal const string ProjectSuggestion = "roslyn_search_files with a filePattern such as '*.csproj' or 'Directory.Build.*', roslyn_read_file, "
			+ "or roslyn_replace_in_file, which refuses an edit that leaves the XML malformed (projectPath optional); "
			+ "roslyn_get_project_info with properties answers a property's evaluated value and the lines that set it, and with items where a package or another item is declared; "
			+ "roslyn_edit_project sets a property or a package's version by name, in whichever file sets it";
		
		const string BuildHint   = "Instead of dotnet build, prefer roslyn_build_project (projectPath optional; configuration for -c): it checks Roslyn's diagnostics first, builds only when they are clean, "
			+ "and lists the errors under the declarations they are in; roslyn_get_diagnostics alone is the quick check that the code compiles.";
		const string RestoreHint = "Instead of dotnet restore, prefer roslyn_restore_packages (projectPath optional): it also reloads the workspace, which does not see the assets file a restore writes.";
		const string CleanHint   = "Instead of dotnet clean, prefer roslyn_clean_solution (projectPath optional).";
		const string TestHint    = "Instead of dotnet test, prefer roslyn_run_tests (projectPath optional; filter for some of the tests): it builds first and answers each failed test "
			+ "with its message and the place in source its stack leads to, so no output needs to be written to a file and searched.";
		const string PackHint    = "Instead of dotnet pack, prefer roslyn_pack_project (projectPath optional; version, configuration for -c, outputPath for -o): it answers each package's path, id and version, "
			+ "also of one that was up to date, which dotnet pack does not name, and says so when no package was made.";
		
		// The dotnet commands the project tools stand for (#668). A package added without a version is
		// dotnet's to resolve, which the hint says.
		const string PackageHint     = "Instead of dotnet add package or dotnet remove package, prefer roslyn_edit_project (action: \"set_item\" with itemType: \"PackageReference\", include: the package and metadata: {Version: …}, or action: \"remove_item\"; projectPath optional) when the version is known: "
			+ "it changes the element where the version is pinned, a props file or Directory.Packages.props included; roslyn_restore_packages then restores.";
		const string PackageListHint = "Instead of dotnet list package, prefer roslyn_get_project_info (projectPath optional): it lists each project's packages, and with items: [\"PackageReference:*\"] the file and line each is declared at.";
		const string PropertyHint    = "Instead of dotnet msbuild -getProperty or -getItem, prefer roslyn_get_project_info with properties: [the names] (projectPath optional): the evaluated value of each and the lines that set it; and with evaluatedItems: [the item types] for the evaluated items, each with its own metadata and the file that declared it.";
		
		const string LineCountSuggestion = "roslyn_get_line_count (filePaths: the files, comma-separated) for the line count of each, and roslyn_get_file_outline for what a file holds";
		
		// What a write by redirection is called in a pipeline's stages, and in the hint.
		const string RedirectName = ">";
		
		static Dictionary<string, Role> Map(params (string Option, Role Role)[] entries)
		{
			var map = new Dictionary<string, Role>(StringComparer.Ordinal);
			
			foreach(var (option, role) in entries)
				map[option] = role;
			
			return map;
		}
		
		static readonly Tool Grep = new(Family.Search, Style.Posix, Dialect.Basic, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Pattern), ("--regexp", Role.Pattern), ("-f", Role.PatternFile), ("--file", Role.PatternFile),
			("-m", Role.Skip), ("--max-count", Role.Skip), ("-A", Role.Skip), ("-B", Role.Skip), ("-C", Role.Skip),
			("--after-context", Role.Skip), ("--before-context", Role.Skip), ("--context", Role.Skip),
			("-d", Role.Skip), ("--directories", Role.Skip), ("-D", Role.Skip), ("--devices", Role.Skip), ("--label", Role.Skip), ("--max-depth", Role.Skip),
			("--include", Role.File), ("--exclude", Role.Skip), ("--exclude-dir", Role.Skip)));
		
		static readonly Tool Rg = new(Family.Search, Style.Posix, Dialect.Perl, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Pattern), ("--regexp", Role.Pattern), ("-f", Role.PatternFile), ("--file", Role.PatternFile),
			("-g", Role.File), ("--glob", Role.File), ("--iglob", Role.File), ("-t", Role.Type), ("--type", Role.Type), ("-T", Role.Skip), ("--type-not", Role.Skip),
			("-m", Role.Skip), ("--max-count", Role.Skip), ("-A", Role.Skip), ("-B", Role.Skip), ("-C", Role.Skip),
			("--after-context", Role.Skip), ("--before-context", Role.Skip), ("--context", Role.Skip),
			("-j", Role.Skip), ("--threads", Role.Skip), ("-M", Role.Skip), ("--max-columns", Role.Skip), ("-E", Role.Skip), ("--encoding", Role.Skip),
			("-r", Role.Skip), ("--replace", Role.Skip), ("-d", Role.Skip), ("--max-depth", Role.Skip), ("--type-add", Role.Skip),
			("--color", Role.Skip), ("--colors", Role.Skip), ("--sort", Role.Skip), ("--sortr", Role.Skip), ("--max-filesize", Role.Skip),
			("--ignore-file", Role.Skip), ("--engine", Role.Skip), ("--pre", Role.Skip), ("--pre-glob", Role.Skip), ("--path-separator", Role.Skip)));
		
		static readonly Tool Findstr = new(Family.Search, Style.Slash, Dialect.Findstr, PatternFirst: true, CaseSensitive: true, Map(
			("/c:", Role.Pattern), ("/g:", Role.PatternFile), ("/f:", Role.Skip), ("/d:", Role.Skip), ("/a:", Role.Skip)));
		
		// Windows' own find.exe, which PowerShell runs for find: a literal search, find "text" file.
		static readonly Tool WinFind = new(Family.Search, Style.Slash, Dialect.Literal, PatternFirst: true, CaseSensitive: true, Map());
		
		static readonly Tool SelectString = new(Family.Search, Style.PowerShell, Dialect.DotNet, PatternFirst: true, CaseSensitive: false, Map(
			("-pattern", Role.Pattern), ("-path", Role.File), ("-literalpath", Role.File), ("-include", Role.File),
			("-exclude", Role.Skip), ("-context", Role.Skip), ("-encoding", Role.Skip), ("-culture", Role.Skip), ("-inputobject", Role.Skip)));
		
		static readonly Tool Head = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(
			("-n", Role.Lines), ("--lines", Role.Lines), ("-c", Role.Unplain), ("--bytes", Role.Unplain)));
		
		static readonly Tool Tail = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(
			("-n", Role.Skip), ("--lines", Role.Skip), ("-c", Role.Skip), ("--bytes", Role.Skip), ("-s", Role.Skip), ("--sleep-interval", Role.Skip), ("--pid", Role.Skip)));
		
		// cat, and the pagers and viewers that read a file the same way; the options are bat's.
		static readonly Tool Cat = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(
			("-l", Role.Skip), ("--language", Role.Skip), ("-r", Role.Unplain), ("--line-range", Role.Unplain), ("-H", Role.Skip), ("--highlight-line", Role.Skip),
			("--theme", Role.Skip), ("--style", Role.Skip), ("-m", Role.Skip), ("--map-syntax", Role.Skip)));
		
		static readonly Tool GetContent = new(Family.Read, Style.PowerShell, Dialect.None, PatternFirst: false, CaseSensitive: false, Map(
			("-path", Role.File), ("-literalpath", Role.File), ("-filter", Role.File), ("-include", Role.File),
			("-totalcount", Role.Lines), ("-head", Role.Lines), ("-first", Role.Lines), ("-tail", Role.Unplain), ("-last", Role.Unplain),
			("-exclude", Role.Skip), ("-encoding", Role.Skip), ("-readcount", Role.Skip), ("-delimiter", Role.Skip), ("-stream", Role.Skip)));
		
		// A read unless -i makes it an edit; its script comes first, as a search's pattern does.
		static readonly Tool Sed = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Pattern), ("--expression", Role.Pattern), ("-f", Role.PatternFile), ("--file", Role.PatternFile), ("-l", Role.Skip), ("--line-length", Role.Skip)),
			OptionalAttached: "-i");
		
		// A read unless -i inplace makes it an edit.
		static readonly Tool Awk = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Pattern), ("--source", Role.Pattern), ("-f", Role.PatternFile), ("--file", Role.PatternFile),
			("-F", Role.Skip), ("--field-separator", Role.Skip), ("-v", Role.Skip), ("--assign", Role.Skip), ("-i", Role.Library), ("--include", Role.Library)));
		
		static readonly Tool SetContent = new(Family.Edit, Style.PowerShell, Dialect.None, PatternFirst: false, CaseSensitive: false, Map(
			("-path", Role.File), ("-literalpath", Role.File), ("-filter", Role.File), ("-include", Role.File),
			("-value", Role.Skip), ("-encoding", Role.Skip), ("-exclude", Role.Skip), ("-stream", Role.Skip)));
		
		static readonly Tool OutFile = new(Family.Edit, Style.PowerShell, Dialect.None, PatternFirst: false, CaseSensitive: false, Map(
			("-filepath", Role.File), ("-literalpath", Role.File), ("-encoding", Role.Skip), ("-width", Role.Skip), ("-inputobject", Role.Skip)));
		
		static readonly Tool Tee = new(Family.Edit, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map());
		
		static readonly Tool Ls = new(Family.List, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(
			("-I", Role.Skip), ("--ignore", Role.Skip), ("--hide", Role.Skip), ("-w", Role.Skip), ("--width", Role.Skip), ("-T", Role.Skip)));
		
		static readonly Tool GetChildItem = new(Family.List, Style.PowerShell, Dialect.None, PatternFirst: false, CaseSensitive: false, Map(
			("-path", Role.File), ("-literalpath", Role.File), ("-filter", Role.File), ("-include", Role.File),
			("-exclude", Role.Skip), ("-depth", Role.Skip), ("-attributes", Role.Skip)));
		
		static readonly Tool Find = new(Family.List, Style.Find, Dialect.None, PatternFirst: false, CaseSensitive: true, Map());
		
		static readonly Tool Fd = new(Family.List, Style.Posix, Dialect.None, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Extension), ("--extension", Role.Extension), ("-t", Role.Skip), ("--type", Role.Skip), ("-d", Role.Skip), ("--max-depth", Role.Skip),
			("-E", Role.Skip), ("--exclude", Role.Skip), ("-S", Role.Skip), ("--size", Role.Skip), ("--changed-within", Role.Skip), ("-c", Role.Skip),
			("--color", Role.Skip), ("-j", Role.Skip), ("--threads", Role.Skip)));
		
		// cut shows a part of each line of a file, which no call says: the hint alone (#668).
		static readonly Tool Cut = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(
			("-c", Role.Skip), ("--characters", Role.Skip), ("-b", Role.Skip), ("--bytes", Role.Skip), ("-f", Role.Skip), ("--fields", Role.Skip),
			("-d", Role.Skip), ("--delimiter", Role.Skip), ("--output-delimiter", Role.Skip)));
		
		// wc -l of files is a line count, which has a call of its own.
		static readonly Tool Wc = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map(("--files0-from", Role.Unplain)));
		
		// A read unless -i makes it an edit, as sed is; its script comes first unless -e gives it.
		static readonly Tool Perl = new(Family.Read, Style.Posix, Dialect.None, PatternFirst: true, CaseSensitive: true, Map(
			("-e", Role.Pattern), ("-E", Role.Pattern), ("-I", Role.Skip), ("-M", Role.Skip), ("-m", Role.Skip), ("-F", Role.Skip)),
			OptionalAttached: "-i");
		
		// A write by redirection (> Foo.cs, >> Foo.cs), which Split hands on as a stage of its own.
		static readonly Tool Redirect = new(Family.Edit, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map());
		
		static readonly Tool Dotnet = new(Family.None, Style.Posix, Dialect.None, PatternFirst: false, CaseSensitive: true, Map());
		
		// The options a call can stand in for, per program; a command given any other gets the hint
		// without a call, and a program without an entry never gets one. Listed rather than ruled
		// out: in review, every shape a rule missed was a call that did something other than the
		// command (a search of the whole workspace for one of the current directory, a listing of
		// what find left out). Declared after the tools, which its keys are.
		static readonly Dictionary<Tool, HashSet<string>> plain = new(ReferenceEqualityComparer.Instance) {
			
			[Grep] = Options("-n", "-i", "-y", "-w", "-E", "-F", "-P", "-H", "-h", "-l", "-r", "-R", "-s", "-I", "-e", "--include", "--regexp",
				"--line-number", "--ignore-case", "--word-regexp", "--extended-regexp", "--fixed-strings", "--perl-regexp",
				"--with-filename", "--no-filename", "--files-with-matches", "--recursive", "--dereference-recursive", "--color", "--colour"),
			
			[Rg] = Options("-n", "-i", "-s", "-S", "-w", "-F", "-P", "-H", "-l", "-N", "-e", "-g", "-t", "--regexp", "--glob", "--type",
				"--no-heading", "--heading", "--line-number", "--no-line-number", "--ignore-case", "--case-sensitive", "--smart-case",
				"--word-regexp", "--fixed-strings", "--pcre2", "--files-with-matches", "--color", "--files"),
			
			[Findstr]      = Options("/s", "/i", "/n", "/l", "/r", "/c:", "/m", "/p"),
			[SelectString] = Options("-pattern", "-simplematch", "-casesensitive", "-allmatches"),
			[Cat]          = Options(),
			[Head]         = Options("-n", "--lines"),
			[Sed]          = Options("-n", "-e", "--quiet", "--silent", "--expression"),
			[GetContent]   = Options("-path", "-literalpath", "-totalcount", "-head", "-first", "-raw"),
			[Ls]           = Options("-l", "-1", "-h"), // not -R: ls -R *.cs lists what the shell expanded here, not the tree
			[GetChildItem] = Options("-path", "-literalpath", "-filter", "-recurse", "-file", "-name"),
			[Find]         = Options(), // its predicates are judged where they are read
			[Fd]           = Options("-e", "--extension"),
		};
		
		static HashSet<string> Options(params string[] options) => new(options, StringComparer.Ordinal);
		
		// The commands that run the command after them, and which of their options take a value.
		static readonly HashSet<string> prefixes      = new(StringComparer.Ordinal) { "sudo", "command", "builtin", "exec", "time", "nohup", "env", "xargs" };
		static readonly HashSet<string> prefixValues  = new(StringComparer.Ordinal) { "-I", "-n", "-P", "-L", "-d", "-s", "-a", "-E", "-u", "-g" };
		
		static readonly Regex assignment = new(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.CultureInvariant);
		static readonly Regex plainWord  = new(@"^[A-Za-z0-9_.]+$", RegexOptions.CultureInvariant);
		static readonly Regex sedPrint   = new(@"^(\d+)(?:,(\d+))?p$", RegexOptions.CultureInvariant);
		
		/// <summary>
		///     The hint for <paramref name="command"/>, as run by bash or, with
		///     <paramref name="powerShell"/>, by PowerShell; <see langword="null"/> for a command
		///     that gets none. One hint per pipeline, three at most.
		/// </summary>
		internal static string? HintFor(string command, bool powerShell) => HintFor(command, powerShell, null, null);
		
		/// <summary>
		///     What a command was to the hook, for its log entry (#668): the kinds of the hints it got,
		///     the programs of its stages, and those of them the parser does not know that were given a
		///     C# or project file, which are the gaps. Names of programs only, never an argument.
		/// </summary>
		internal sealed class Trace
		{
			public readonly List<string> Kinds    = [];
			public readonly List<string> Programs = [];
			public readonly List<string> Unknown  = [];
			
			// A hint was left out because every file was a scratch file outside the session (#676).
			public bool Scratch;
		}
		
		// What the log may name: a plain word. No dot, so no file name, and nothing with a path.
		static readonly Regex programWord = new(@"^[A-Za-z][A-Za-z0-9_-]{0,31}$", RegexOptions.CultureInvariant);
		static readonly Regex verbWord    = new(@"^[a-z][a-z-]{1,19}$", RegexOptions.CultureInvariant);
		
		// The options of the commands that run another (sudo, env, xargs) that are known to take no
		// value. Behind any other option the next word may be its value and not the program.
		// ProgramAt reads those options by one list for all of them, which is right for xargs alone:
		// sudo -n takes no value, and the word ProgramAt skips for it is the program. So each command
		// has its own lists here, and what is on neither hides the program's name.
		static bool PrefixHides(List<string> tokens, int at)
		{
			var prefix = "";
			
			for(var i = 0; i < at; i++) {
				
				var token = tokens[i];
				
				if(token.Length < 2 || token[0] != '-') {
					
					if(prefixes.Contains(ProgramName(token).ToLowerInvariant()))
						prefix = ProgramName(token).ToLowerInvariant();
					
					continue;
				}
				
				var known = token == "--" || token.StartsWith("--", StringComparison.Ordinal) && token.Contains('=') || prefix switch {
					
					"xargs" => token is "-0" or "-r" or "-t" or "-x" or "-p" or "--null" or "--no-run-if-empty" || prefixValues.Any(option => token.StartsWith(option, StringComparison.Ordinal)),
					"sudo"  => token is "-H" or "-k" or "-b" or "-A" or "-S" or "-u" or "-g",
					"env"   => token is "-i" or "-0" or "-u",
					_       => false,
				};
				
				if(!known)
					
					return true;
			}
			
			return false;
		}
		
		// A file written by redirection into a temporary directory: a scratch copy is no edit the
		// write tools are for. Only what is known to be scratch: an absolute path is how agents
		// name a file of the workspace too.
		static bool Elsewhere(string path)
			=> path.StartsWith("/dev/", StringComparison.Ordinal) || path.Split('/', '\\').Any(part => {
				
				// A directory named tmp or temp, and a variable of that name ($TMPDIR, $env:TEMP, %TEMP%).
				var name = part.Trim('$', '%', '{', '}');
				
				name = name[(name.LastIndexOf(':') + 1)..];
				
				return name.Equals("tmp", StringComparison.OrdinalIgnoreCase) || name.Equals("temp", StringComparison.OrdinalIgnoreCase) || name.Equals("tmpdir", StringComparison.OrdinalIgnoreCase);
			})
		;
		
		/// <summary>
		///     Whether a path names a scratch file or directory outside the session (#676): one through a
		///     temporary directory (<see cref="Elsewhere"/>) whose place is known (<see cref="Placed"/>)
		///     and lies under none of <paramref name="homes"/>, the session's directory and the roots of
		///     the servers that serve it, each as written and with its links resolved. The hint for such
		///     a file named a call that does not work there without a <c>projectPath</c>: decompiled
		///     source and throwaway scripts in a scratch directory got the advice, and the tool then
		///     refused the path. Whatever cannot be placed keeps its hint: a relative path, which is the
		///     session's own, a variable that is not the temporary directory's, and everything while the
		///     session's directory is not known. A workspace that itself lies in a temporary directory
		///     keeps its hints, being a home.
		/// </summary>
		internal static bool ScratchOutside(string path, Lazy<string[]?>? homes)
		{
			if(homes is null || path.Length == 0 || !Elsewhere(path))
				
				return false;
			
			try {
				
				if(Placed(path) is not { } placed || homes.Value is not { } known)
					
					return false;
				
				var full = Path.GetFullPath(placed);
				
				// Both spellings: a temporary directory is often a link (/tmp on macOS), and the session's
				// directory is reported by its real path.
				var real = SecurityBoundary.ResolveLinks(full);
				
				foreach(var home in known)
					if(Under(full, home) || real is not null && Under(real, home))
						
						return false;
				
				return true;
			}
			catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException) {
				
				// A path that cannot be read as one says nothing: the hint stays.
				return false;
			}
			
			static bool Under(string path, string home) => SecurityBoundary.PathComparer.Equals(path, home) || SecurityBoundary.IsUnderDirectory(path, home);
		}

		// Where a path of a command is on this machine, when that can be said without a shell: a path
		// given in full, the temporary directory's variable ($TMPDIR, $env:TEMP, %TEMP%) with what
		// follows it, and on Windows the spellings a Unix shell has for a drive (/d/x, /mnt/d/x,
		// /cygdrive/d/x) and for the temporary directory (/tmp/x). Null for anything else.
		static string? Placed(string path)
		{
			if(path[0] is '$' or '%') {
				
				var end  = path.AsSpan().IndexOfAny('/', '\\');
				var name = (end < 0 ? path : path[..end]).Trim('$', '%', '{', '}');
				
				// The environment's variable, as its shell spells it: in any case for cmd and PowerShell
				// (%TEMP%, $env:temp), in capitals elsewhere, where $tmp is a script's own.
				var anyCase = path[0] == '%' || name.Contains(':');
				
				name = name[(name.LastIndexOf(':') + 1)..];
				
				// Without the separators the rest begins with: $TMPDIR//x.cs would be a path from the root.
				return (anyCase ? name.ToUpperInvariant() : name) is "TMPDIR" or "TEMP" or "TMP"
					? Path.Combine(Path.GetTempPath(), end < 0 ? "" : path[(end + 1)..].TrimStart('/', '\\'))
					: null;
			}
			
			if(OperatingSystem.IsWindows() && path[0] == '/') {
				
				foreach(var prefix in (ReadOnlySpan<string>) ["/mnt/", "/cygdrive/", "/"])
					if(path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length && char.IsAsciiLetter(path[prefix.Length])
					   && (path.Length == prefix.Length + 1 || path[prefix.Length + 1] == '/'))
						
						return $"{path[prefix.Length]}:{(path.Length == prefix.Length + 1 ? "/" : path[(prefix.Length + 1)..])}";
				
				if(path == "/tmp" || path.StartsWith("/tmp/", StringComparison.Ordinal))
					
					return Path.Combine(Path.GetTempPath(), path.Length > 5 ? path[5..].TrimStart('/') : "");
				
				return null;
			}
			
			return Path.IsPathFullyQualified(path) ? path : null;
		}
		
		static void Note(Trace trace, List<string> tokens, Stage? stage, bool loose)
		{
			var at = ProgramAt(tokens, 0, out _);
			
			if(at >= tokens.Count || trace.Programs.Count >= 16)
				
				return;
			
			var token = tokens[at];
			var name  = ProgramName(token).ToLowerInvariant();
			
			if(at == 0 && token == RedirectName)
				name = "(redirection)";
			
			// Only a plain word that stands where a command does is named. Anything else may be a part
			// of the command's text: a word inside parentheses or quotes, a path, a file name, what is
			// assigned to (Name = …), and the word behind an option of sudo, env or xargs that may be
			// that option's value.
			else if(loose || !programWord.IsMatch(name) || token.AsSpan().IndexOfAny('/', '\\') >= 0
				|| at + 1 < tokens.Count && tokens[at + 1].StartsWith('=')
				|| PrefixHides(tokens, at))
				
				name = "(other)";
			
			// git and dotnet are named with their verb: git diff is no gap, git grep was one. A verb is
			// lower case letters; dotnet App.dll and dotnet app.cs name a file.
			else if(name is "git" or "dotnet" && at + 1 < tokens.Count && verbWord.IsMatch(tokens[at + 1]))
				name += " " + tokens[at + 1];
			
			if(!trace.Programs.Contains(name))
				trace.Programs.Add(name);
			
			if(stage is null && name[0] != '(' && !trace.Unknown.Contains(name) && tokens.Skip(at + 1).Any(token => KindOf(token) != Kinds.None))
				trace.Unknown.Add(name);
		}
		
		// A stage that only cuts each line down to its first characters (| cut -c1-200): what the
		// stage before it shows is still what a call for it shows, since the tools bound a line
		// themselves. Only this shape: cut -f selects fields, and every other filter changes which
		// lines there are.
		static readonly Regex trimArguments = new(@"^-[cb] ?(?:1-\d*|-\d+)$", RegexOptions.CultureInvariant);
		
		static bool IsTrim(List<string> tokens)
		{
			var at = ProgramAt(tokens, 0, out var fed);
			
			return !fed && at < tokens.Count && ProgramName(tokens[at]).ToLowerInvariant() == "cut" && trimArguments.IsMatch(string.Join(' ', tokens.Skip(at + 1)));
		}
		
		internal static string? HintFor(string command, bool powerShell, Trace? trace, Lazy<string[]?>? homes)
		{
			var hints  = new List<string>();
			var csharp = false;
			
			// A cd earlier in the command line moves where the shell resolves relative paths, and the
			// calls take them against the workspace root: after one, the hints go without calls.
			var moved = false;
			
			// The reads a call can stand for, each with the hint it got: two or more are one call (#649).
			var reads = new List<(string Hint, Stage Stage, (string File, int? Start, int? End) Place)>();
			
			// The stages the log must not name a program of, which only a trace asks for.
			var loose = trace is null ? null : new HashSet<List<string>>(ReferenceEqualityComparer.Instance);
			
			foreach(var pipeline in Split(command, powerShell, loose)) {
				
				Stage? best = null;
				
				// The places the pipeline's stages name, and whether a stage works on files without
				// naming a place (rg -t cs Foo): a pipeline whose places are all scratch outside the
				// session gets no hint (see ScratchOutside).
				var named    = new List<string>();
				var unscoped = false;
				
				// The stages at the pipeline's end that only trim lines: the one before them is its last.
				var last = pipeline.Count - 1;
				
				while(last > 0 && IsTrim(pipeline[last]))
					last--;
				
				// What the stages before this one handed on. What a stage read (cat a.cs | grep) is the
				// input of the next one; what it listed (find | grep) is only names, unless the next stage
				// was handed them as files: by xargs, by find -exec, or as PowerShell's file objects,
				// which Select-String alone takes as files (a native grep gets the listing's text). Such
				// a stage gets the hint, never a call: which stages between keep the list whole (sort,
				// head, Where-Object, grep -v) has no end, and review found a new one each round.
				var readKinds   = Kinds.None;
				var listedKinds = Kinds.None;
				
				for(var index = 0; index < pipeline.Count; index++) {
					
					var stage = StageOf(pipeline[index], 0, powerShell);
					
					if(trace is not null)
						Note(trace, pipeline[index], stage, loose!.Contains(pipeline[index]));
					
					if(stage is null)
						continue;
					
					if(stage.Family >= Family.Build) {
						
						Add(stage.Family switch {
							
							Family.Build       => BuildHint,
							Family.Restore     => RestoreHint,
							Family.Test        => TestHint,
							Family.Pack        => PackHint,
							Family.Package     => PackageHint,
							Family.PackageList => PackageListHint,
							Family.Property    => PropertyHint,
							_                  => CleanHint,
						}, stage.Family);
						continue;
					}
					
					for(var s = stage; s is not null; s = s.Exec) {
						
						s.Last = index >= last;
						
						// A stage that named no file works on what came down the pipe: a search on what was
						// read, and on what was listed when it was handed the files. An edit takes files from
						// the pipe only through xargs; a write after a read or a search (| Out-File hits.txt,
						// | tee copy.txt) names a file of its own.
						if(s.Kinds == Kinds.None && !s.NamedOther && s.Family is Family.Search or Family.Edit) {
							
							if(s.Family == Family.Search)
								s.Kinds = readKinds;
							
							if(s.Fed || powerShell && s.Tool == SelectString)
								s.Kinds |= listedKinds;
							
							s.Inherited = true;
						}
						
						if(s.Kinds == Kinds.None)
							continue;
						
						// Where the stage works: the files and directories of another kind it named (a
						// search's directory, a file searched beside the C# one), and its own files. A
						// wildcard name without a directory (--include '*.cs', find -name '*.cs') is a
						// pattern for the places named beside it; without one it is the session's files,
						// and so is a plain name (cat /tmp/notes.txt Foo.cs) wherever it stands.
						var before = named.Count;
						
						named.AddRange(s.Others);
						
						foreach(var target in s.Targets)
							if(s.Others.Count == 0 || target.AsSpan().IndexOfAny('/', '\\') >= 0 || target.AsSpan().IndexOfAny("*?[{") < 0)
								named.Add(target);
						
						unscoped |= !s.Inherited && named.Count == before;
						
						if(s.Family == Family.Read)
							readKinds |= s.Kinds;
						
						else
							listedKinds |= s.Kinds;
						
						if(best is null || s.Family > best.Family)
							best = s;
					}
				}
				
				var scratch = best is not null && !unscoped && named.Count > 0 && named.TrueForAll(place => ScratchOutside(place, homes));
				
				if(scratch && trace is not null)
					trace.Scratch = true;
				
				if(best is not null && !scratch) {
					
					var hint = FileHint(best, withCall: !moved);
					
					Add(hint, best.Family);
					csharp |= best.Kinds.HasFlag(Kinds.CSharp);
					
					if(!moved && best.Family == Family.Read && ReadPlace(best) is { } place && !reads.Exists(read => read.Place == place))
						reads.Add((hint, best, place));
				}
				
				if(pipeline[0].Count > 0 && ProgramName(pipeline[0][0]).ToLowerInvariant() is "cd" or "pushd" or "popd" or "chdir" or "set-location" or "sl" or "push-location" or "pop-location")
					moved = true;
			}
			
			// Several reads are answered with the one call that makes them, in the place of the
			// first: a call per command would say that the tools take a call per place. Also the
			// reads past the three hints a command gets.
			if(reads.Count > 1) {
				
				var at = hints.IndexOf(reads[0].Hint);
				
				foreach(var read in reads)
					hints.Remove(read.Hint);
				
				// Worded for C# when any of the files is: the first read may be a project file.
				var named = reads.Find(read => read.Stage.Kinds.HasFlag(Kinds.CSharp)).Stage ?? reads[0].Stage;
				var one   = FileHint(named, withCall: false) + " For these commands, one call: " + RangesCall(reads.Take(20).Select(read => read.Place)) + ".";
				
				if(at >= 0)
					hints.Insert(Math.Min(at, hints.Count), one);
				else if(hints.Count < 3)
					hints.Add(one);
			}
			
			if(hints.Count == 0)
				
				return null;
			
			return "ℹ️ RoslynMcp: " + string.Join(" ", hints) + (csharp ? " These use the Roslyn compiler, so results are semantically accurate." : "");
			
			void Add(string hint, Family family)
			{
				if(hints.Count < 3 && !hints.Contains(hint)) {
					
					hints.Add(hint);
					
					// Once per kind: two reads are one hint in the end.
					if(trace is not null && family.ToString().ToLowerInvariant() is var kind && !trace.Kinds.Contains(kind))
						trace.Kinds.Add(kind);
				}
			}
		}
		
		static string FileHint(Stage stage, bool withCall)
		{
			var csharp = stage.Kinds.HasFlag(Kinds.CSharp);
			
			var suggestion = stage.Family switch {
				
				Family.List     => ListSuggestion,
				_ when stage.Tool == Wc => LineCountSuggestion,
				_ when !csharp  => ProjectSuggestion,
				Family.Read     => ReadSuggestion,
				Family.Search   => SearchSuggestion,
				_               => EditSuggestion,
			};
			
			var call = !withCall || stage.Unplain ? null : stage.Family switch {
				
				Family.Search => SearchCall(stage, csharp),
				Family.Read   => stage.Tool == Wc ? LineCountCall(stage) : ReadCall(stage),
				Family.List   => ListCall(stage),
				_             => null,
			};
			
			return $"Instead of {stage.Shown} on {(csharp ? ".cs files" : "project and props files")}, prefer {suggestion}."
				+ (call is null ? "" : $" For this command: {call}.");
		}
		
		// ── The calls ────────────────────────────────────────────────────────────────────────
		
		static string? SearchCall(Stage stage, bool csharp)
		{
			if(!PlainSearch(stage) || stage.Pattern is not { Length: > 0 } pattern || stage.PatternUnknown)
				
				return null;
			
			var flags         = stage.Flags;
			var grep          = stage.Name is "grep" or "egrep" or "fgrep";
			var dialect       = stage.Name switch { "egrep" => Dialect.Extended, "fgrep" => Dialect.Literal, _ => stage.Tool.Dialect };
			var caseSensitive = stage.Tool.CaseSensitive;
			var word          = flags.Contains("-w") || flags.Contains("--word-regexp");
			
			// findstr /C: is a literal string unless /R makes it a regular expression.
			if(flags.Contains("-F") || flags.Contains("--fixed-strings") || HasSwitch(stage, "-simplematch") || flags.Contains("/l") || flags.Contains("/c:") && !flags.Contains("/r"))
				dialect = Dialect.Literal;
			
			else if(grep && (flags.Contains("-E") || flags.Contains("--extended-regexp")))
				dialect = Dialect.Extended;
			
			else if(flags.Contains("-P") || flags.Contains("--perl-regexp") || flags.Contains("--pcre2"))
				dialect = Dialect.Perl;
			
			if(flags.Contains("-i") || flags.Contains("-y") || flags.Contains("--ignore-case") || flags.Contains("/i"))
				caseSensitive = false;
			
			if(stage.Name == "rg" && (flags.Contains("-S") || flags.Contains("--smart-case")))
				caseSensitive = pattern.Any(char.IsUpper);
			
			if(stage.Name == "rg" && (flags.Contains("-s") || flags.Contains("--case-sensitive")) || HasSwitch(stage, "-casesensitive"))
				caseSensitive = true;
			
			// findstr takes the words of a pattern given without /C: as alternatives.
			if(dialect == Dialect.Literal && stage.Name == "findstr" && !flags.Contains("/c:") && pattern.Contains(' '))
				
				return null;
			
			string regex;
			var    literal = false;
			
			switch(dialect) {
				
				case Dialect.Literal when word:
					regex = $@"\b{Regex.Escape(pattern)}\b";
					word  = false;
					break;
				
				case Dialect.Literal:
					regex   = pattern;
					literal = true;
					break;
				
				case Dialect.Basic when !BasicMeansTheSame(pattern):
				case Dialect.Extended when pattern.Contains("[[:") || pattern.Contains(@"\<") || pattern.Contains(@"\>"):
				case Dialect.Findstr when !plainWord.IsMatch(pattern):
				case Dialect.Perl or Dialect.DotNet when pattern.Contains("[[:"):
					
					return null;
				
				default:
					regex = pattern;
					break;
			}
			
			if(word)
				regex = $@"\b(?:{regex})\b";
			
			var names = new List<string>();
			
			foreach(var target in stage.Targets) {
				
				// A glob with a directory (--include=src/*.cs) is not every file of its name.
				if(HasDirectory(target))
					
					return null;
				
				if(KindOf(target) != Kinds.None && !names.Contains(target))
					names.Add(target);
			}
			
			var filePattern = names.Count switch {
				
				0     => stage.Glob,
				1     => names[0],
				<= 8  => "{" + string.Join(",", names) + "}",
				_     => null,
			};
			
			// A search without a filePattern covers the C# files only.
			if(filePattern is null && !csharp)
				
				return null;
			
			var call = new StringBuilder("roslyn_search_files(pattern: ").Append(Quote(regex));
			
			if(filePattern is not null and not "*.cs")
				call.Append(", filePattern: ").Append(Quote(filePattern));
			
			if(literal)
				call.Append(", mode: \"literal\"");
			
			if(caseSensitive)
				call.Append(", caseSensitive: true");
			
			return call.Append(')').ToString();
		}

		// A search a call can stand in for: one that recurses from the current directory over the files
		// its name globs select. A file or glob given as an argument is expanded by the shell in its own
		// directory alone, and a search handed its files down a pipe searches what the stages before it
		// left, which no call says.
		static bool PlainSearch(Stage stage)
			=> !stage.Unplain && !stage.NamedOther && !stage.PositionalFile && !stage.Inherited && Allowed(stage) && Recursive(stage)
		;

		static bool Recursive(Stage stage)
			=> stage.Name == "rg" || stage.Shown == "git grep" || stage.Flags.Contains("/s")
			|| stage.Flags.Contains("-r") || stage.Flags.Contains("-R") || stage.Flags.Contains("--recursive") || stage.Flags.Contains("--dereference-recursive")
		;

		// Whether every option the stage was given is one its program's call stands in for. PowerShell
		// takes a parameter by an unambiguous start of its name (-r for -Recurse).
		static bool Allowed(Stage stage)
		{
			if(!plain.TryGetValue(stage.Tool, out var options))
				
				return false;
			
			foreach(var flag in stage.Flags)
				if(!options.Contains(flag) && !(stage.Tool.Style == Style.PowerShell && flag.Length >= 2 && options.Any(option => option.StartsWith(flag, StringComparison.Ordinal))))
					
					return false;
			
			return true;
		}
		
		// A basic regular expression (grep without -E) reads ( ) { } | + ? as themselves and \( \|
		// as the operators, the other way round from .NET. Escapes that mean the same character in
		// both are fine.
		static bool BasicMeansTheSame(string pattern)
		{
			if(pattern.Contains("[[:"))
				
				return false;
			
			for(var i = 0; i < pattern.Length; i++) {
				
				var c = pattern[i];
				
				if(c == '\\') {
					
					if(i + 1 >= pattern.Length || @".[]*^$\/".IndexOf(pattern[i + 1]) < 0)
						
						return false;
					
					i++;
				}
				else if(@"(){}|+?".IndexOf(c) >= 0)
					
					return false;
			}
			
			return true;
		}

		// Whether a path names a directory, apart from ./ and a leading **/, which stand for the root
		// and for anywhere below it.
		static bool HasDirectory(string path)
		{
			var rest = path.Replace('\\', '/');
			
			if(rest.StartsWith("./", StringComparison.Ordinal))
				rest = rest[2..];
			
			if(rest.StartsWith("**/", StringComparison.Ordinal))
				rest = rest[3..];
			
			return rest.Contains('/');
		}

		// A switch of the stage, which PowerShell also takes by an unambiguous start of its name
		// (-Case for -CaseSensitive), as Allowed takes it.
		static bool HasSwitch(Stage stage, string name)
			=> stage.Flags.Contains(name)
			|| stage.Tool.Style == Style.PowerShell && stage.Flags.Any(flag => flag.Length >= 2 && name.StartsWith(flag, StringComparison.Ordinal))
		;
		
		// wc -l of files named outright is the line count of each, which one call answers.
		static string? LineCountCall(Stage stage)
		{
			if(stage.NamedOther || stage.Targets.Count is 0 or > 8 || !(stage.Flags.Contains("-l") || stage.Flags.Contains("--lines"))
				|| stage.Flags.Any(flag => flag is not ("-l" or "--lines")) || stage.Targets.Any(target => target.AsSpan().IndexOfAny("*?{[,") >= 0))
				
				return null;
			
			return $"roslyn_get_line_count(filePaths: {Quote(string.Join(",", stage.Targets))})";
		}
		
		static string? ReadCall(Stage stage)
		{
			if(ReadPlace(stage) is not { } place)
				
				return null;
			
			var call = new StringBuilder("roslyn_read_file(filePath: ").Append(Quote(place.File));
			
			if(place.Start is not null)
				call.Append(", startLine: ").Append(place.Start);
			
			if(place.End is not null)
				call.Append(", endLine: ").Append(place.End);
			
			return call.Append(')').ToString();
		}
		
		/// <summary>
		///     The one call for the reads of several commands (#649): a chain of sed and cat over a
		///     handful of files is what agents gave as the reason for the shell, and a call per
		///     command beside it said that the tools cost a call per place.
		/// </summary>
		static string RangesCall(IEnumerable<(string File, int? Start, int? End)> places)
		{
			var call  = new StringBuilder("roslyn_read_file(ranges: [");
			var first = true;
			
			foreach(var (file, start, end) in places) {
				
				call.Append(first ? "{filePath: " : ", {filePath: ").Append(Quote(file));
				
				if(start is not null || end is not null)
					call.Append(", lines: \"").Append(start ?? 1).Append('-').Append(end).Append('"');
				
				call.Append('}');
				first = false;
			}
			
			return call.Append("])").ToString();
		}
		
		// The file a read stage shows and its lines, where a call says the same.
		static (string File, int? Start, int? End)? ReadPlace(Stage stage)
		{
			// One file, shown whole or by its first lines, and not cut down by a later stage. head -n -5
			// shows all but the last lines, which no range of the call says.
			if(stage.Unplain || stage.NamedOther || !stage.Last || stage.Lines is <= 0 || !Allowed(stage) || stage.Targets.Count != 1 || stage.Targets[0].AsSpan().IndexOfAny("*?{[") >= 0)
				
				return null;
			
			int? start = null;
			int? end   = stage.Lines is > 0 ? stage.Lines : null;
			
			// sed shows a line range only with -n and a script that prints one.
			if(stage.Name == "sed") {
				
				if(!stage.Flags.Contains("-n") || stage.Pattern is not { } script || sedPrint.Match(script.Trim()) is not { Success: true } range
					|| !int.TryParse(range.Groups[1].Value, out var first))
					
					return null;
				
				var last = first;
				
				if(range.Groups[2].Success && !int.TryParse(range.Groups[2].Value, out last))
					
					return null;
				
				start = first;
				end   = last;
			}
			
			return (stage.Targets[0], start, end);
		}
		
		static string? ListCall(Stage stage)
			=> ListPattern(stage, out var recursive) is { } pattern
				? $"roslyn_list_files(pattern: {Quote(pattern)}{(recursive ? "" : ", recursive: false")})"
				: null
		;

		// The roslyn_list_files pattern that lists what the stage lists, relative to the workspace root:
		// one name glob, from where the listing starts.
		static string? ListPattern(Stage stage, out bool recursive)
		{
			recursive = false;
			
			// A listing that a later stage filters or cuts down (| findstr Foo, | head -5) shows
			// something other than the files.
			if(stage.Unplain || stage.NamedOther || !stage.Last || !Allowed(stage))
				
				return null;
			
			string? name;
			
			switch(stage.Name) {
				
				case "find":
					name      = stage.ListName;
					recursive = true;
					break;
				
				case "fd":
					name      = stage.Pattern is null ? stage.Glob : null;
					recursive = true;
					break;
				
				case "rg":
					name      = stage.PositionalFile ? null : stage.Targets.Count switch { 0 => stage.Glob, 1 when stage.Glob is null => stage.Targets[0], _ => null }; // a file argument is expanded by the shell where it is; -g matches at every depth
					recursive = true;
					break;
				
				default:
					name      = stage.Targets.Count == 1 ? stage.Targets[0] : null;
					recursive = stage.Flags.Contains("-R") || stage.Flags.Contains("--recursive")
						|| stage.Tool.Style == Style.PowerShell && stage.Flags.Any(flag => flag.Length >= 2 && "-recurse".StartsWith(flag, StringComparison.Ordinal));
					break;
			}
			
			if(name is null)
				
				return null;
			
			name = name.Replace('\\', '/');
			
			var directory = stage.Directory?.Replace('\\', '/');
			
			if(directory is not null) {
				
				if(directory.StartsWith("./", StringComparison.Ordinal))
					directory = directory[2..];
				
				directory = directory.TrimEnd('/');
				
				if(directory is "" or ".")
					directory = null;
			}
			
			// Only a path below the workspace root can be put as a pattern relative to it.
			if(Outside(name) || directory is not null && Outside(directory))
				
				return null;
			
			if(name.Contains('/'))
				
				return recursive && !name.Contains("**") || directory is not null ? null : name;
			
			return (directory is null ? "" : directory + "/") + (recursive ? "**/" : "") + name;
			
			static bool Outside(string path) => path.StartsWith('/') || path.StartsWith('~') || path.Contains(':') || path.Split('/').Contains("..");
		}
		
		static string Quote(string value) => JsonSerializer.Serialize(value, RoslynMcpJson.Compact);
		
		// ── What an argument names ───────────────────────────────────────────────────────────
		
		internal static Kinds KindOf(string value)
		{
			if(value.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
				
				return Kinds.CSharp;
			
			if(value.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
				
				return Kinds.Project;
			
			// A brace group of extensions: *.{cs,csproj}.
			var brace = value.LastIndexOf(".{", StringComparison.Ordinal);
			var kinds = Kinds.None;
			
			if(brace >= 0 && value.EndsWith('}'))
				foreach(var extension in value[(brace + 2)..^1].Split(','))
					if(extension.Length > 0 && !extension.Contains('{'))
						kinds |= KindOf("." + extension);
			
			return kinds;
		}
		
		static void AddTarget(Stage stage, string value)
		{
			// find -exec's {} stands for the file found.
			if(value == "{}")
				
				return;
			
			// The current directory, which is the workspace root as long as no cd moved it. A listing
			// that names it beside another directory lists both, which no one pattern says.
			if(value is "." or "./" or ".\\") {
				
				// A place like any other: the session's directory searched beside a scratch one.
				stage.Others.Add(value);
				
				if(stage.Family == Family.List) {
					
					stage.Unplain  |= stage.Directory is not null;
					stage.RootNamed = true;
				}
				
				return;
			}
			
			var kinds = KindOf(value);
			
			if(kinds == Kinds.None) {
				
				stage.Others.Add(value);
				
				// Not a file of the kind the hint is about: for a listing, where it starts, of which
				// a call can say one; for anything else, a scope the call cannot say.
				if(stage.Family != Family.List)
					stage.NamedOther = true;
				
				else if(stage.Directory is null && !stage.RootNamed)
					stage.Directory = value;
				
				else
					stage.Unplain = true;
				
				return;
			}
			
			stage.Kinds |= kinds;
			stage.Targets.Add(value);
		}
		
		static void Apply(Stage stage, Role role, string value)
		{
			switch(role) {
				
				case Role.Pattern:
					stage.PatternUnknown |= stage.PatternGiven;
					stage.Pattern         = stage.PatternGiven ? null : value;
					stage.PatternGiven    = true;
					break;
				
				case Role.PatternFile:
					stage.PatternGiven   = true;
					stage.PatternUnknown = true;
					break;
				
				// rg -g '!*.cs' leaves those files out, which no filePattern says.
				case Role.File when value.StartsWith('!'):
					stage.Unplain = true;
					break;
				
				case Role.File:
					AddTarget(stage, value);
					break;
				
				// A second type or extension widens the selection past the one glob a call is given.
				case Role.Type when value.ToLowerInvariant() is "cs" or "csharp":
					stage.Unplain |= stage.Glob is not null;
					stage.Kinds   |= Kinds.CSharp;
					stage.Glob   ??= "*.cs";
					break;
				
				case Role.Type when value.Equals("msbuild", StringComparison.OrdinalIgnoreCase):
					stage.Unplain |= stage.Glob is not null;
					stage.Kinds   |= Kinds.Project;
					stage.Glob   ??= "*.{csproj,props,targets}";
					break;
				
				case Role.Extension when KindOf("." + value.TrimStart('.')) is var kinds and not Kinds.None:
					stage.Unplain |= stage.Glob is not null;
					stage.Kinds   |= kinds;
					stage.Glob   ??= "*." + value.TrimStart('.');
					break;
				
				case Role.Type or Role.Extension:
					stage.Unplain = true;
					break;
				
				case Role.Lines when int.TryParse(value, out var lines):
					stage.Lines = lines;
					break;
				
				case Role.Library when value == "inplace":
					stage.Family = Family.Edit;
					break;
				
				case Role.Unplain:
					stage.Unplain = true;
					break;
			}
		}
		
		// ── One stage ────────────────────────────────────────────────────────────────────────
		
		// Where a stage's program is: past variable assignments and the commands that run the command
		// after them. fed: xargs is among those, so the program's files come from the stage before.
		static int ProgramAt(List<string> tokens, int start, out bool fed)
		{
			var at = start;
			
			fed = false;
			
			while(at < tokens.Count) {
				
				if(assignment.IsMatch(tokens[at])) {
					
					at++;
					continue;
				}
				
				var prefix = ProgramName(tokens[at]).ToLowerInvariant();
				
				if(!prefixes.Contains(prefix))
					break;
				
				fed |= prefix == "xargs";
				
				for(at++; at < tokens.Count && tokens[at].Length > 1 && tokens[at][0] == '-'; at++)
					if(prefixValues.Contains(tokens[at]))
						at++;
			}
			
			return at;
		}
		
		static Stage? StageOf(List<string> tokens, int start, bool powerShell)
		{
			var at = ProgramAt(tokens, start, out var fed);
			
			if(at >= tokens.Count)
				
				return null;
			
			var shown = ProgramName(tokens[at]);
			var name  = shown.ToLowerInvariant();
			
			if(name == "dotnet") {
				
				var verb   = at + 1 < tokens.Count ? tokens[at + 1].ToLowerInvariant() : "";
				var rest   = tokens.Skip(at + 2);
				var second = at + 2 < tokens.Count ? tokens[at + 2].ToLowerInvariant() : "";
				
				bool Has(string word) => rest.Any(token => token.Equals(word, StringComparison.OrdinalIgnoreCase));
				
				// dotnet add [project] package X, and the newer dotnet package add X. A listing of what
				// is outdated or vulnerable asks the feeds, which no tool here does.
				var family = verb switch {
					
					"build"   => Family.Build,
					"restore" => Family.Restore,
					"clean"   => Family.Clean,
					"test"    => Family.Test,
					"pack"    => Family.Pack,
					"add" or "remove" when Has("package")                 => Family.Package,
					"package" when second is "add" or "remove"            => Family.Package,
					"list" or "package" when (verb == "list" ? Has("package") : second == "list")
						&& !rest.Any(token => token is "--outdated" or "--vulnerable" or "--deprecated" or "--include-transitive") => Family.PackageList,
					"msbuild" when rest.Any(token => token.TrimStart('-', '/') is var option && (option.StartsWith("getProperty", StringComparison.OrdinalIgnoreCase) || option.StartsWith("getItem", StringComparison.OrdinalIgnoreCase))) => Family.Property,
					_ => Family.None,
				};
				
				return family == Family.None ? null : new Stage(Dotnet, name, "dotnet " + verb) { Family = family };
			}
			
			if(name == "git" && at + 1 < tokens.Count && tokens[at + 1] == "grep") {
				
				at++;
				name  = "grep";
				shown = "git grep";
			}
			
			if(name == RedirectName)
				shown = "writing with >";
			
			// PowerShell runs Windows' find.exe for find, unless a find from elsewhere comes first on
			// the path; only that one takes predicates.
			var tool = name == "find" && powerShell && !tokens.Skip(at + 1).Any(token => token.StartsWith('-'))
				? WinFind
				: ToolFor(name, powerShell);
			
			if(tool is null)
				
				return null;
			
			var stage       = new Stage(tool, name, shown) { Fed = fed };
			var positionals = new List<string>();
			
			switch(tool.Style) {
				
				case Style.Posix:      ReadPosix(stage, tokens, at + 1, positionals);                break;
				case Style.PowerShell: ReadPowerShell(stage, tokens, at + 1, positionals);           break;
				case Style.Slash:      ReadSlash(stage, tokens, at + 1, positionals);                break;
				case Style.Find:       ReadFind(stage, tokens, at + 1, powerShell);                  break;
			}
			
			// rg --files lists the files it would search, and takes no pattern.
			if(name == "rg" && stage.Flags.Contains("--files"))
				stage.Family = Family.List;
			
			var first = 0;
			
			if(tool.PatternFirst && !(name == "rg" && stage.Family == Family.List) && !stage.PatternGiven && positionals.Count > 0) {
				
				stage.Pattern = positionals[0];
				first         = 1;
			}
			
			// A file or glob as an argument is expanded by the shell in its own directory, which a
			// search call over the workspace does not stand for.
			for(var i = first; i < positionals.Count; i++) {
				
				stage.PositionalFile |= KindOf(positionals[i]) != Kinds.None;
				AddTarget(stage, positionals[i]);
			}
			
			if(name == "sed" && (stage.Flags.Contains("-i") || stage.Flags.Contains("--in-place")) || name == "perl" && stage.Flags.Contains("-i"))
				stage.Family = Family.Edit;
			
			// perl with a script file runs a program that may do anything with the files it is given;
			// only a one-liner over them (-e, -n, -p, -i) is a read or an edit of them.
			if(name == "perl" && !stage.Flags.Any(flag => flag is "-e" or "-E" or "-n" or "-p" or "-i"))
				
				return null;
			
			return stage;
		}
		
		static Tool? ToolFor(string name, bool powerShell) => name switch {
			
			"grep" or "egrep" or "fgrep"                                => Grep,
			"rg"                                                        => Rg,
			"findstr"                                                   => Findstr,
			"select-string" or "sls"                                    => SelectString,
			"head"                                                      => Head,
			"tail"                                                      => Tail,
			"cat" or "type" or "gc" or "get-content" when powerShell    => GetContent,
			"cat" or "bat" or "less" or "more" or "nl"                  => Cat,
			"sed"                                                       => Sed,
			"perl"                                                      => Perl,
			"cut"                                                       => Cut,
			"wc"                                                        => Wc,
			RedirectName                                                => Redirect,
			"awk" or "gawk"                                             => Awk,
			"set-content" or "add-content" when powerShell              => SetContent,
			"out-file" when powerShell                                  => OutFile,
			"tee"                                                       => Tee,
			"ls" or "dir" or "gci" or "get-childitem" when powerShell   => GetChildItem,
			"ls"                                                        => Ls,
			"find"                                                      => Find,
			"fd"                                                        => Fd,
			_                                                           => null,
		};
		
		// The program's name as typed, without its directory and without .exe.
		internal static string ProgramName(string token)
		{
			var name = token[(token.LastIndexOfAny(['/', '\\']) + 1)..];
			
			return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
		}
		
		static void ReadPosix(Stage stage, List<string> tokens, int from, List<string> positionals)
		{
			var options = stage.Tool.Options;
			var ended   = false;
			
			for(var i = from; i < tokens.Count; i++) {
				
				var token = tokens[i];
				
				if(ended || token.Length < 2 || token[0] != '-') {
					
					positionals.Add(token);
					continue;
				}
				
				if(token == "--") {
					
					ended = true;
					continue;
				}
				
				if(token.StartsWith("--", StringComparison.Ordinal)) {
					
					var equals = token.IndexOf('=');
					var option = equals < 0 ? token : token[..equals];
					
					stage.Flags.Add(option);
					
					if(options.TryGetValue(option, out var role))
						Apply(stage, role, equals >= 0 ? token[(equals + 1)..] : i + 1 < tokens.Count ? tokens[++i] : "");
					
					continue;
				}
				
				// head -50 is head -n 50.
				if(stage.Tool == Head && int.TryParse(token.AsSpan(1), out var lines)) {
					
					stage.Flags.Add("-n");
					stage.Lines = lines;
					continue;
				}
				
				// A cluster of short options; the first that takes a value takes the rest of the
				// cluster, or else the next argument.
				for(var j = 1; j < token.Length; j++) {
					
					var option = "-" + token[j];
					
					stage.Flags.Add(option);
					
					if(options.TryGetValue(option, out var role)) {
						
						Apply(stage, role, j + 1 < token.Length ? token[(j + 1)..] : i + 1 < tokens.Count ? tokens[++i] : "");
						break;
					}
					
					// sed -i.bak: what follows is a suffix, not more options.
					if(option == stage.Tool.OptionalAttached)
						break;
				}
			}
		}
		
		static void ReadPowerShell(Stage stage, List<string> tokens, int from, List<string> positionals)
		{
			for(var i = from; i < tokens.Count; i++) {
				
				var token = tokens[i];
				
				if(token.Length < 2 || token[0] != '-' || !char.IsLetter(token[1])) {
					
					positionals.Add(token);
					continue;
				}
				
				var colon     = token.IndexOf(':');
				var parameter = (colon < 0 ? token : token[..colon]).ToLowerInvariant();
				
				stage.Flags.Add(parameter);
				
				if(stage.Tool.Options.TryGetValue(parameter, out var role))
					Apply(stage, role, colon >= 0 ? token[(colon + 1)..] : i + 1 < tokens.Count ? tokens[++i] : "");
			}
		}
		
		static void ReadSlash(Stage stage, List<string> tokens, int from, List<string> positionals)
		{
			for(var i = from; i < tokens.Count; i++) {
				
				var token = tokens[i];
				
				if(token.Length < 2 || token[0] != '/' || token.Length > 2 && token[2] != ':') {
					
					positionals.Add(token);
					continue;
				}
				
				var option = (token.Length > 2 ? token[..3] : token).ToLowerInvariant();
				
				stage.Flags.Add(option);
				
				if(token.Length > 2 && stage.Tool.Options.TryGetValue(option, out var role))
					Apply(stage, role, token[3..]);
			}
		}
		
		// find's predicates. Only -name and -iname with a C# or MSBuild name, -type f, -print, -print0
		// and -exec keep a call: every other predicate narrows the listing or changes what it is
		// (! -name lists the files it names not, -path a directory, -maxdepth the depth).
		static void ReadFind(Stage stage, List<string> tokens, int from, bool powerShell)
		{
			var predicates = false;
			
			for(var i = from; i < tokens.Count; i++) {
				
				var token = tokens[i];
				
				switch(token) {
					
					case "-exec" or "-execdir" or "-ok" or "-okdir": {
						
						var command = new List<string>();
						
						for(i++; i < tokens.Count && tokens[i] is not (";" or "+"); i++)
							command.Add(tokens[i]);
						
						if(stage.Exec is null && StageOf(command, 0, powerShell) is { } exec) {
							
							exec.Fed   = true;
							stage.Exec = exec;
						}
						
						predicates = true;
						break;
					}
					
					case "-name" or "-iname": {
						
						predicates = true;
						
						if(i + 1 >= tokens.Count)
							break;
						
						var value = tokens[++i];
						
						// A second name is a further condition, which one pattern does not say.
						stage.Unplain |= stage.ListName is not null || KindOf(value) == Kinds.None;
						
						if(KindOf(value) != Kinds.None) {
							
							stage.ListName ??= value;
							AddTarget(stage, value);
						}
						
						break;
					}
					
					case "-type":
						
						predicates = true;
						
						if(i + 1 < tokens.Count && tokens[++i] != "f")
							stage.Unplain = true;
						
						break;
					
					case "-print" or "-print0":
						predicates = true;
						break;
					
					default:
						
						// The starting points come before the first predicate. Any other predicate and its
						// value are passed over, and leave the hint without a call; a path pattern still
						// says the kind of file the command is about.
						if(token.StartsWith('-') || token is "!" or "(" or ")") {
							
							predicates    = true;
							stage.Unplain = true;
							
							if(token is "-path" or "-ipath" or "-wholename" or "-iwholename" && i + 1 < tokens.Count && KindOf(tokens[i + 1]) != Kinds.None)
								AddTarget(stage, tokens[++i]);
						}
						else if(!predicates)
							AddTarget(stage, token);
						
						break;
				}
			}
		}
		
		// ── The command line ─────────────────────────────────────────────────────────────────
		
		/// <summary>
		///     The pipelines of a command line, each a list of stages, each a list of words with the
		///     shell's quoting removed. Pipelines end at <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>,
		///     <c>&amp;</c>, a line break, a parenthesis and a block's brace; stages at <c>|</c>. A
		///     redirection and its target are left out, as are comments and here-documents; a C# or
		///     project file a redirection writes comes as a last stage of its own, named
		///     <see cref="RedirectName"/> (#668), unless it is written somewhere else than the workspace
		///     (<see cref="Elsewhere"/>). <paramref name="loose"/>, when given, collects the stages whose
		///     first word does not stand where a command may: an argument list, an array, a pattern of
		///     a case statement, a quoted word.
		/// </summary>
		static List<List<List<string>>> Split(string text, bool powerShell, HashSet<List<string>>? loose)
		{
			var pipelines = new List<List<List<string>>>();
			var stages    = new List<List<string>>();
			var words     = new List<string>();
			var word      = new StringBuilder();
			var inWord    = false; // a quoted empty string is a word too
			var skipNext  = false; // the target of a redirection
			var writes    = false; // that redirection writes its target
			var written   = new List<string>();
			
			// For the log's program names (loose): whether the next stage starts where a command may
			// stand, whether the word being read held a quote, whether a stage's first word did, the
			// parentheses that are open, and the case statements, whose patterns are no commands.
			var atCommand  = true;
			var quoted     = false;
			var headQuoted = false;
			var parens     = new List<bool>(); // per open parenthesis: whether a command may stand in it
			var cases      = 0;                // case statements not yet ended by esac
			var escape    = powerShell ? '`' : '\\';
			
			string? hereDocument = null;
			
			for(var i = 0; i < text.Length; i++) {
				
				var c = text[i];
				
				switch(c) {
					
					case '\'':
						
						inWord = true;
						quoted = true;
						
						for(i++; i < text.Length; i++) {
							
							if(text[i] == '\'') {
								
								// PowerShell writes a quote inside single quotes twice.
								if(powerShell && i + 1 < text.Length && text[i + 1] == '\'') {
									
									word.Append('\'');
									i++;
									continue;
								}
								
								break;
							}
							
							word.Append(text[i]);
						}
						
						break;
					
					case '"':
						
						inWord = true;
						quoted = true;
						
						for(i++; i < text.Length; i++) {
							
							var q = text[i];
							
							if(q == '"') {
								
								if(powerShell && i + 1 < text.Length && text[i + 1] == '"') {
									
									word.Append('"');
									i++;
									continue;
								}
								
								break;
							}
							
							// Inside double quotes bash's backslash escapes only these; PowerShell's
							// backtick escapes anything.
							if(q == escape && i + 1 < text.Length && (powerShell || text[i + 1] is '"' or '\\' or '$' or '`')) {
								
								word.Append(text[++i]);
								continue;
							}
							
							word.Append(q);
						}
						
						break;
					
					case var e when e == escape:
						
						inWord = true;
						
						// An escaped line break continues the line.
						if(i + 1 < text.Length && text[++i] is not ('\n' or '\r'))
							word.Append(text[i]);
						
						break;
					
					// A PowerShell here-string (@' … '@ on lines of its own) is one quoted word: a quote
					// inside it ends nothing, and its lines are no commands.
					case '@' when powerShell && i + 2 < text.Length && text[i + 1] is '\'' or '"' && text[i + 2] is '\n' or '\r':
						
						var close = text.IndexOf("\n" + text[i + 1] + "@", i + 2, StringComparison.Ordinal);
						var until = close < 0 ? text.Length : close;
						
						word.Append(text, i + 2, until - (i + 2));
						
						inWord = true;
						quoted = true;
						i      = close < 0 ? text.Length - 1 : close + 2;
						break;
					
					case '#' when !inWord:
						
						while(i + 1 < text.Length && text[i + 1] != '\n')
							i++;
						
						break;
					
					case '|':
						
						if(i + 1 < text.Length && text[i + 1] == '|') {
							
							i++;
							EndPipeline();
						}
						else
							EndStage();
						
						atCommand = parens.Count == 0 || parens[^1];
						
						break;
					
					case '\n':
						
						EndPipeline();
						atCommand = parens.Count == 0 || parens[^1];
						
						if(hereDocument is not null) {
							
							// The lines of a here-document are text, up to the line that ends it.
							while(i + 1 < text.Length) {
								
								var end  = text.IndexOf('\n', i + 1);
								var line = (end < 0 ? text[(i + 1)..] : text[(i + 1)..end]).Trim();
								
								i = end < 0 ? text.Length : end;
								
								if(line == hereDocument)
									break;
							}
							
							hereDocument = null;
						}
						
						break;
					
					case '&' or ';' or '\r' or '(' or ')':
					case '{' when !inWord && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])):
					case '}' when !inWord:
						
						// Where a command may stand next: behind a separator, a block's brace, $( and a
						// parenthesis that itself stands where a command may. Not behind one that opens
						// an argument list or an array, nor behind one that closes.
						var next = c switch {
							
							'(' => word.Length > 0 ? word[^1] == '$' : words.Count == 0 && atCommand,
							')' => false,
							_   => parens.Count == 0 || parens[^1],
						};
						
						if(c == '(')
							parens.Add(next);
						
						else if(c == ')') {
							
							if(parens.Count > 0)
								parens.RemoveAt(parens.Count - 1);
							
							// A parenthesis that closes nothing ends a pattern of a case statement the
							// parser did not see begin: what stands before it is no command.
							else {
								
								atCommand = false;
								
								foreach(var earlier in stages)
									loose?.Add(earlier);
							}
						}
						
						EndPipeline();
						atCommand = next;
						break;
					
					case '<' or '>':
						
						// A file descriptor's number before it belongs to the redirection (2>&1).
						if(inWord && word.ToString().All(char.IsAsciiDigit)) {
							
							word.Clear();
							inWord = false;
						}
						else
							EndWord();
						
						if(c == '<' && !powerShell && i + 1 < text.Length && text[i + 1] == '<' && (i + 2 >= text.Length || text[i + 2] != '<')) {
							
							hereDocument = HereDocumentEnd(text, i + 2);
							i++;
						}
						
						while(i + 1 < text.Length && text[i + 1] is '>' or '&' or '|')
							i++;
						
						skipNext = true;
						writes   = c == '>';
						break;
					
					default:
						
						if(char.IsWhiteSpace(c))
							EndWord();
						
						else {
							
							word.Append(c);
							inWord = true;
						}
						
						break;
				}
			}
			
			EndPipeline();
			
			return pipelines;
			
			void EndWord()
			{
				if(inWord) {
					
					if(skipNext) {
						
						skipNext = false;
						
						// A C# or project file written by redirection is a write no program names
						// (cat > Foo.cs <<EOF, echo … >> Foo.cs): how a file is made from the shell.
						if(writes && KindOf(word.ToString()) != Kinds.None && !Elsewhere(word.ToString()))
							written.Add(word.ToString());
					}
					else {
						
						headQuoted |= words.Count == 0 && quoted;
						
						// Inside a case statement a pattern stands where a command does (hidden) … ;;),
						// so nothing in one is named, up to its esac.
						if(!powerShell && !quoted && word.Length == 4 && word.ToString() == "case" && (words.Count == 0 || words.Count == 1 && words[0] is "do" or "then" or "else"))
							cases++;
						words.Add(word.ToString());
					}
				}
				
				word.Clear();
				inWord = false;
				quoted = false;
			}
			
			void EndStage()
			{
				EndWord();
				
				if(words.Count > 0) {
					
					stages.Add(words);
					
					if(!atCommand || headQuoted || cases > 0)
						loose?.Add(words);
					
					if(cases > 0 && words[0] == "esac")
						cases--;
				}
				
				words      = [];
				skipNext   = false;
				headQuoted = false;
			}
			
			void EndPipeline()
			{
				EndStage();
				
				// The files the pipeline's redirections write, as its last stage.
				if(written.Count > 0) {
					
					stages.Add([RedirectName, ..written]);
					written = [];
				}
				
				if(stages.Count > 0)
					pipelines.Add(stages);
				
				stages = [];
			}
		}
		
		// The word that ends a here-document begun at <<, without its quotes and the - of <<-.
		static string HereDocumentEnd(string text, int at)
		{
			if(at < text.Length && text[at] == '-')
				at++;
			
			while(at < text.Length && text[at] is ' ' or '\t')
				at++;
			
			var end = new StringBuilder();
			
			for(; at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not (';' or '|' or '&' or '<' or '>'); at++)
				if(text[at] is not ('\'' or '"' or '\\'))
					end.Append(text[at]);
			
			return end.ToString();
		}
	}
}
