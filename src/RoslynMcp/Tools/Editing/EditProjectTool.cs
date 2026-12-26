using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

/// <summary>
///     <c>roslyn_edit_project</c> (#527): a property set or an item added, changed or removed in
///     the project files, named by what it is and not by the text around it. An agent that
///     bumped a package edited three files with <c>sed</c>, because where a version is pinned
///     (the project file, a props file above it, <c>Directory.Packages.props</c>) is the half of
///     the edit a text tool leaves to its caller.
///     <para>
///         The files are those <see cref="ProjectEvaluation.AuthoredFiles(string, SecurityBoundary)"/>
///         reads for a property's <c>set_in</c>: what a person edits, inside the boundary. Which
///         element is meant is never guessed between equals: several that could be are an
///         error with each of them, and <c>condition</c> or <c>filePath</c> picks. An edit is
///         spans of the file's text (<see cref="ProjectXml"/>), so nothing but the element
///         changes, and it is written as every edit tool writes: backups first, the file's own
///         encoding, and the reload flagged that a project file's change needs.
///     </para>
///     <para>
///         Text, not evaluation: an element counts by its name and its place, a condition is
///         compared as written, and an item that comes from a glob or from the SDK is in no
///         file and cannot be changed here.
///     </para>
/// </summary>
[McpServerToolType]
internal sealed partial class EditProjectTool : RoslynMcpTool
{
	readonly BackupStore backups;
	
	public EditProjectTool(WorkspaceResolver workspace, FileLogger logger, PaginationCache paginationCache, BackupStore backups)
		: base(workspace, logger, paginationCache) { this.backups = backups; }
	
	const int MaxCandidates = 20;
	
	// What MSBuild takes as the name of a property, an item type or a piece of metadata. No
	// dot: XML has one in a name and MSBuild refuses the project.
	[GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
	private static partial Regex Identifier();
	
	// Attributes of an item element that are no metadata: set as one, they would change which item it is.
	static readonly string[] NotMetadata = ["Include", "Update", "Remove", "Exclude", "Condition", "Label"];
	
	/// <summary>A file of the project as read: its text, the encoding to write it back in, and its elements.</summary>
	sealed class Loaded(string path, string shown, string text, Encoding encoding, ProjectXml xml)
	{
		public string     Path     => path;
		public string     Shown    => shown;
		public string     Text     => text;
		public Encoding   Encoding => encoding;
		public ProjectXml Xml      => xml;
	}
	
	sealed record Place(Loaded File, ProjectXml.Element Element);
	
	/// <summary>What a call comes to before anything is written: the edits of each file, or why there are none.</summary>
	sealed class Planned
	{
		public readonly Dictionary<Loaded, List<ProjectXml.Edit>> Edits    = [];
		public readonly List<ProjectChange>                       Changes  = [];
		public readonly List<string>                              Cautions = [];
		
		public ErrorResult? Stop;
		
		/// <summary>A package's version goes on a reference, because no pin of it was seen: wrong when a file that holds one was not read.</summary>
		public bool VersionOnReference;
		
		public void Add(Loaded file, ProjectXml.Edit edit) => (Edits.TryGetValue(file, out var edits) ? edits : Edits[file] = []).Add(edit);
		
		public void Note(Loaded file, ProjectXml.Element? element, string what, string change)
			=> Changes.Add(new(file.Shown, element?.Line, what, change) { Condition = element is null ? null : ProjectXml.ConditionOf(element) });
	}
	
	[McpServerTool(Name = "roslyn_edit_project", Title = "Edit Project", Destructive = true, OpenWorld = false, Idempotent = true)]
	[Description(
		"EXPERIMENTAL. Sets or removes an MSBuild property, or adds, changes or removes an item (a PackageReference, a ProjectReference, an InternalsVisibleTo, ...) " +
		"in a project's files, named by what it is: no text around it needs quoting. Returns each element changed (file, line, what changed) and a backup_token per file written. " +
		"Use this instead of a text edit when where a thing is set is part of the question: the project file, the Directory.Build.props / Directory.Build.targets / " +
		"Directory.Packages.props above it and the files those import by a literal path are all looked at, and the element that sets it is the one changed. " +
		"A package's Version under central package management is changed in Directory.Packages.props, and a new package is added to both files. " +
		"action: 'set_property' (name, value), 'remove_property' (name), 'set_item' (itemType, include, metadata: adds the item or changes the metadata of the one declared), " +
		"'remove_item' (itemType, include). " +
		"With a solution as projectPath, set_item changes every declaration of the item in the solution's projects (a package's version in all of them at once); " +
		"the other actions need one project, or filePath. " +
		"Where several elements could be meant (conditions, or a project file and a props file) nothing is written and the answer lists them as candidates: " +
		"pass condition as a candidate has it, or filePath. Without either, an element without a condition is preferred, then one in the project file itself. " +
		"Only the element changes: every other character of the file, its indentation and line endings stay. " +
		"dryRun: true answers the changes without writing, which is also how to ask where something is set. " +
		"Read off the text, without evaluating: an item that no file declares (it comes from a glob or the SDK) cannot be changed, and a condition is compared as written. " +
		"For a property's evaluated value and where it is set, use roslyn_get_project_info; for any other change of a project file, roslyn_replace_in_file. " +
		"The workspace reloads at the next call that needs it; a changed package needs roslyn_restore_packages. " +
		"Requires a .csproj to be present.")]
	public async Task<object> EditProject(
		[Description("What to do: 'set_property', 'remove_property', 'set_item' or 'remove_item'.")] string action,
		CancellationToken cancellationToken,
		[Description(OptionalProjectPathDescription)] string? projectPath = null,
		[Description("The property's name, for set_property and remove_property, e.g. 'LangVersion'.")] string? name = null,
		[Description("The property's new value, for set_property, as MSBuild is to read it ('$(Other)' stays a reference). An empty string sets it empty.")] string? value = null,
		[Description("The kind of item, for set_item and remove_item, e.g. 'PackageReference', 'ProjectReference', 'InternalsVisibleTo'.")] string? itemType = null,
		[Description("Which item: its Include, e.g. a package id ('Newtonsoft.Json') or a path ('../Lib/Lib.csproj'). Compared without regard to case or the direction of slashes.")] string? include = null,
		[Description("For set_item: the item's metadata to set, e.g. { \"Version\": \"13.0.3\", \"PrivateAssets\": \"all\" }. A value of null removes that metadata. Metadata not named stays. Written as the item has it (attribute or child element), and as an attribute where it is new.")] Dictionary<string, string?>? metadata = null,
		[Description("The Condition of the element meant, as written on it or its group, e.g. \"'$(Configuration)' == 'Debug'\". Picks one of several elements; where none has it, a new element is added under it. Default: none.")] string? condition = null,
		[Description("The one file to change, relative to the workspace root, e.g. 'Directory.Build.props': picks among several files that set the thing, and is where a new element goes. Default: the file that sets it, else the project file.")] string? filePath = null,
		[Description("Answer what would change without writing. Default: false.")] bool dryRun = false)
	{
		using var scope = BeginTool("roslyn_edit_project", name ?? include, new { action, name, itemType, include, condition, filePath, dryRun });
		
		action    = (action ?? "").Trim().ToLowerInvariant();
		condition = string.IsNullOrWhiteSpace(condition) ? null : condition.Trim();
		name      = name?.Trim();
		itemType  = itemType?.Trim();
		include   = include?.Trim();
		
		if(Invalid(action, name, value, itemType, include, metadata) is { } invalid)
			
			return scope.Error(new ErrorResult(invalid));
		
		if(!TryResolveProjectArg(projectPath, out projectPath, out var projectError))
			
			return scope.Error(projectError);
		
		if(!TryResolveWorkspaceInfo(projectPath, out var rootPath, out var isMSBuild, out var csprojPath, out var wsError))
			
			return scope.Error(wsError);
		
		if(!isMSBuild)
			
			return scope.Error(new ErrorResult("No .csproj found: the workspace was built from the source files of a directory (AdhocWorkspace), and there is no project file to edit."));
		
		if(!TryResolveFileContext(projectPath, out _, out var boundary, out var contextError))
			
			return scope.Error(contextError);
		
		// One project, or every project of a solution. A multi-targeted project is one file.
		string[] projectFiles;
		string?  primaryPath = null;
		
		if(ResolvedSolutionPath(projectPath) is not null) {
			
			if(!TryResolveSolution(projectPath, out var solution, out var solutionError))
				
				return scope.Error(solutionError);
			
			projectFiles = [..solution.Projects.Select(project => project.FilePath).OfType<string>().Distinct(SecurityBoundary.PathComparer)];
		}
		else {
			
			primaryPath  = ResolvedTargetPath(projectPath, csprojPath);
			projectFiles = [primaryPath];
		}
		
		string? onlyPath = null;
		
		if(!string.IsNullOrWhiteSpace(filePath)) {
			
			onlyPath = ResolveFilePath(filePath, rootPath, boundary, PathUse.Edit, out var ambiguousFile);
			
			if(ambiguousFile is not null)
				
				return scope.Error(ambiguousFile);
			
			if(onlyPath is null)
				
				return scope.Failed("file not found", FileNotFoundError(filePath, rootPath));
			
			// MSBuild's own files only: a nuget.config or a .resx is XML with no property group in it.
			if(Path.GetExtension(onlyPath) is not { } extension
				|| !(extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase) || extension.Equals(".props", StringComparison.OrdinalIgnoreCase) || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)))
				
				return scope.Error(new ErrorResult($"'{filePath}' is no project, props or targets file.", "For any other file, use roslyn_replace_in_file."));
		}
		
		// The files, the project's own first: what a person edits, and inside the boundary.
		var paths = new List<string>();
		var seen  = new HashSet<string>(SecurityBoundary.PathComparer);
		
		// AuthoredFiles passes over a file it cannot read, and a file that was not looked at is
		// one whose elements are taken for absent: a version is then written where a pin
		// already is. So the project file and the Directory files above it are listed by name
		// as well, and read below, where a failure is kept with the file's name; for an import
		// that was skipped only the fact is known.
		var incomplete = false;
		var outside    = new List<string>();
		
		foreach(var projectFile in projectFiles) {
			
			cancellationToken.ThrowIfCancellationRequested();
			
			// By name only what the boundary allows, as AuthoredFiles lists: a solution can hold a
			// project from a directory that is not trusted.
			if(!boundary.IsPathAllowed(projectFile))
				outside.Add(projectFile);
			
			else if(seen.Add(projectFile))
				paths.Add(projectFile);
			
			var authored = ProjectEvaluation.AuthoredFiles(projectFile, boundary, _ => true, out _, out var whole);
			
			foreach(var (path, _) in authored)
				if(seen.Add(path))
					paths.Add(path);
			
			incomplete |= !whole;
		}
		
		foreach(var above in ProjectEvaluation.DirectoryFilesAbove(projectFiles))
			if(boundary.IsPathAllowed(above) && seen.Add(above))
				paths.Add(above);
		
		if(onlyPath is not null && seen.Add(onlyPath))
			paths.Add(onlyPath);
		
		var files  = new List<Loaded>();
		List<string> unread = [..outside.Select(path => $"{Path.GetRelativePath(rootPath, path)} (outside what the workspace may read)")];
		
		foreach(var path in paths) {
			
			var shown = Path.GetRelativePath(rootPath, path);
			
			try {
				
				var (text, encoding) = FileReader.ReadForEdit(path, FileReader.DocumentLimit);
				
				if(ProjectXml.TryParse(text, out var malformed) is { } xml)
					files.Add(new(path, shown, text, encoding, xml));
				else
					unread.Add($"{shown} ({malformed})");
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
				unread.Add($"{shown} ({ex.Message})");
			}
		}
		
		Loaded? Of(string? path) => path is null ? null : files.FirstOrDefault(file => SecurityBoundary.PathComparer.Equals(file.Path, path));
		
		var (primary, only) = (Of(primaryPath), Of(onlyPath));
		
		// The file an edit would go into has to be one that was read. Any other that was not
		// is said: what it sets was not seen.
		if((onlyPath is not null && only is null) || (primaryPath is not null && primary is null))
			
			return scope.Error(new ErrorResult(
				$"The file to edit could not be read: {string.Join("; ", unread)}.",
				"A file that is malformed XML is repaired as text, with roslyn_replace_in_file. A file outside what the workspace may read is not edited by any tool of the server."));
		
		var plan = new Planned();
		
		switch(action) {
			case "set_property":    SetProperty(plan, files, primary, only, name!, value!, condition); break;
			case "remove_property": RemoveProperty(plan, files, primary, only, name!, condition); break;
			case "set_item":        SetItem(plan, files, primary, only, itemType!, include!, metadata ?? [], condition); break;
			default:                RemoveItem(plan, files, primary, only, itemType!, include!, condition); break;
		}
		
		if(plan.Stop is { } stop)
			
			return scope.Error(stop);
		
		// An element is added because nothing was seen to set the thing, which is not known
		// while a file was not read. A call that names the file to add to has said where.
		if((unread.Count > 0 || incomplete) && only is null && (plan.VersionOnReference || plan.Changes.Any(change => change.Line is null)))
			
			return scope.Error(new ErrorResult(
				"Nothing was written: the edit would add an element or a version to a reference, and not every file of the project could be read, so whether one of them already sets it is not known"
					+ (unread.Count > 0 ? $": {string.Join("; ", unread)}." : " (a file one of them imports)."),
				"Retry when the file can be read, or name the file the element goes into with filePath."));
		
		if(unread.Count > 0)
			plan.Cautions.Add($"Not looked at, since it could not be read as XML: {string.Join("; ", unread)}.");
		
		else if(incomplete)
			plan.Cautions.Add("A file the project files import could not be read and was not looked at.");
		
		var caution = plan.Cautions.Count > 0 ? string.Join(" ", plan.Cautions) : null;
		
		if(plan.Edits.Count == 0)
			
			return scope.Outcome("nothing to change", new EditProjectResult(false, action, [..plan.Changes]) {
				Message = "Nothing to change: the files already say what was asked.", Caution = caution
			});
		
		// Each file as the edits leave it, checked before anything is written: the XML is still
		// well-formed, and the file's encoding holds every character.
		var writes = new List<(Loaded File, string Text, byte[] Bytes)>();
		
		foreach(var (file, edits) in plan.Edits) {
			
			var changed = ProjectXml.Apply(file.Text, edits);
			
			if(ProjectXml.TryParse(changed, out var broken) is null)
				
				return scope.Error(new ErrorResult(
					$"The edit would leave '{file.Shown}' as malformed XML ({broken}), so nothing was written.",
					"Make the change as text, with roslyn_replace_in_file."));
			
			if(!FileWriter.TryEncode(changed, file.Encoding, out var bytes, out var unencodable))
				
				return scope.Failed("character not in the file's encoding", Unencodable(file.Shown, unencodable!, file.Encoding));
			
			writes.Add((file, changed, bytes));
		}
		
		scope.Record($"{plan.Changes.Count} change(s) in {writes.Count} file(s)");
		
		if(dryRun)
			
			return scope.Outcome("dry run", new EditProjectResult(false, action, [..plan.Changes]) {
				Message = $"Dry run: {plan.Changes.Count} change(s) in {writes.Count} file(s) would be written.", Caution = caution
			});
		
		// Backups of every file before the first write, as a batch of edits saves them.
		var tokens = new Dictionary<Loaded, string?>();
		
		try {
			
			foreach(var (file, _, bytes) in writes) {
				
				tokens[file] = await backups.SavePreAsync(file.Path, projectPath, "roslyn_edit_project");
				await backups.SavePostAsync(file.Path, projectPath, "roslyn_edit_project", bytes);
			}
		}
		catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
			
			return scope.Error(new ErrorResult(
				$"Write aborted: a backup could not be saved ({ex.Message}). No file was modified.",
				"Resolve the issue (disk space or permissions) and retry."));
		}
		
		var written = new List<EditedProjectFile>();
		
		// One write of several failed: what was written stays written and is named, with the
		// token that puts each file back, the failing file's own included.
		ErrorResult Failure(Loaded file, string what) => new(
			$"{what} Its backup_token is {tokens[file] ?? "not there: no backup was saved"}. " + (written.Count == 0
				? "No other file was written."
				: $"Already written: {string.Join(", ", written.Select(one => $"{one.File} (backup_token {one.BackupToken})"))}."),
			BackupRecoveryHint(file.Shown));
		
		foreach(var (file, changed, bytes) in writes) {
			
			try {
				await workspace.ApplyTextChange(projectPath, file.Path, SourceText.From(changed, file.Encoding));
			}
			catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException) {
				
				return scope.Error(Failure(file, $"Write failed for '{file.Shown}', which may be in an inconsistent state: {ex.Message}."));
			}
			
			if(await TryRecoverTruncation(file.Shown, file.Path, projectPath, bytes) is { } truncated)
				
				return scope.Error(Failure(file, truncated.Error ?? $"'{file.Shown}' was left empty by the write."));
			
			written.Add(new(file.Shown, tokens[file]));
		}
		
		var packages = itemType is not null && itemType.StartsWith("Package", StringComparison.OrdinalIgnoreCase);
		
		return scope.Outcome($"{plan.Changes.Count} change(s)", new EditProjectResult(true, action, [..plan.Changes]) {
			Files   = [..written],
			Caution = caution,
			Hint    = packages
				? "The packages a project references changed: roslyn_restore_packages restores them and reloads the workspace."
				: "The workspace reloads at the next call that needs it. roslyn_local_history (action: apply) with a file's backup_token puts that file back."
		});
	}
	
	/// <summary>What is wrong with a call's arguments, before any file is looked at; null for a call that can be made.</summary>
	static string? Invalid(string action, string? name, string? value, string? itemType, string? include, Dictionary<string, string?>? metadata)
	{
		switch(action) {
			
			case "set_property" or "remove_property":
				
				if(string.IsNullOrEmpty(name) || !Identifier().IsMatch(name))
					
					return $"{action} needs name, the property's name: letters, digits, '_' and '-', beginning with a letter or '_'.";
				
				if(action == "set_property" && value is null)
					
					return "set_property needs value. An empty string sets the property empty; remove_property takes its element out.";
				
				return itemType is not null || include is not null || metadata is not null ? $"{action} takes name" + (action == "set_property" ? " and value" : "") + ": itemType, include and metadata belong to set_item and remove_item." : null;
			
			case "set_item" or "remove_item":
				
				if(string.IsNullOrEmpty(itemType) || !Identifier().IsMatch(itemType))
					
					return $"{action} needs itemType, the kind of item, e.g. 'PackageReference': letters, digits, '_' and '-'.";
				
				if(string.IsNullOrEmpty(include) || include.Contains(';') || include.Any(char.IsControl))
					
					return $"{action} needs include, the one item meant: a package id or a path, without ';'.";
				
				if(name is not null || value is not null)
					
					return $"{action} takes itemType and include" + (action == "set_item" ? ", and metadata for what to set on the item" : "") + ": name and value belong to set_property.";
				
				if(action == "remove_item" && metadata is { Count: > 0 })
					
					return "remove_item takes the item out whole. To remove one piece of metadata, use set_item with that metadata set to null.";
				
				foreach(var key in metadata?.Keys.AsEnumerable() ?? [])
					if(!Identifier().IsMatch(key) || NotMetadata.Contains(key, StringComparer.OrdinalIgnoreCase))
						
						return $"'{key}' is no metadata name: letters, digits, '_' and '-'. Include, Update, Remove, Exclude, Condition and Label say which item an element is, and are not set here.";
				
				// MSBuild knows metadata without regard to case, so two spellings are one piece of
				// metadata given two values.
				if(metadata?.Keys.GroupBy(key => key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } twice)
					
					return $"metadata names '{twice.Key}' more than once, in different case: MSBuild reads those as one.";
				
				// A line break or a tab in an attribute is read back as a space.
				if(metadata?.FirstOrDefault(one => one.Value is not null && one.Value.Any(char.IsControl)) is { Key: not null } control)
					
					return $"The value of '{control.Key}' holds a control character (a line break or a tab), which an XML attribute does not keep.";
				
				return null;
			
			default:
				
				return $"Unknown action '{action}'. Use 'set_property', 'remove_property', 'set_item' or 'remove_item'.";
		}
	}
	
	/// <summary>
	///     Which of the elements that could be meant are. Narrowed by the file and the condition
	///     the call names; without a condition, an element under none comes before one under some,
	///     and then one in the project file itself before one in a file above it. What is still
	///     several after that is several: <c>Several</c> is set and nothing is chosen for the
	///     caller. <paramref name="every"/> takes all that the call's own words leave.
	/// </summary>
	static (List<Place> Chosen, bool Several) Select(List<Place> all, string? condition, Loaded? only, Loaded? primary, bool every)
	{
		List<Place> left = [..all.Where(place =>
			(only is null || place.File == only)
			&& (condition is null || Under(place.Element, condition)))];
		
		if(every || left.Count <= 1)
			
			return (left, false);
		
		if(condition is null && left.Any(place => ProjectXml.ConditionOf(place.Element) is null))
			left = [..left.Where(place => ProjectXml.ConditionOf(place.Element) is null)];
		
		if(left.Count > 1 && only is null && primary is not null && left.Any(place => place.File == primary))
			left = [..left.Where(place => place.File == primary)];
		
		return (left, left.Count > 1);
	}
	
	// Whether an element is under a condition as a call names it: all of its conditions joined, its own, or its group's.
	static bool Under(ProjectXml.Element element, string condition)
		=> ProjectXml.SameCondition(ProjectXml.ConditionOf(element), condition)
		|| ProjectXml.SameCondition(element["Condition"], condition)
		|| element.Parent is { } group && ProjectXml.SameCondition(group["Condition"], condition)
	;
	
	static string Cut(string text, int max = 200)
	{
		text = text.Trim();
		
		return text.Length <= max ? text : text[..max] + "…";
	}
	
	// An element as an answer shows it: a property whole, an item by its start tag.
	static ProjectElementInfo Shown(Place place, bool whole)
		=> new(place.File.Shown, place.Element.Line, ProjectXml.ConditionOf(place.Element),
			Cut(place.File.Text[place.Element.Start..(whole ? place.Element.End : place.Element.OpenEnd)]))
	;
	
	static ErrorResult SeveralError(string what, List<Place> places, bool whole)
		=> new ProjectCandidatesError(
			$"{what} in {places.Count} places that could each be meant, so nothing was changed.",
			"Pick one: pass condition as a candidate has it, or filePath for the candidate's file.") {
			Candidates = [..places.Take(MaxCandidates).Select(place => Shown(place, whole))]
		}
	;
	
	// The elements a change did not touch that say something about the same thing.
	static void NoteOthers(Planned plan, List<Place> all, List<Place> chosen, string verb, string then)
	{
		List<Place> others = [..all.Except(chosen)];
		
		if(others.Count > 0)
			plan.Cautions.Add($"Also {verb} in {string.Join(", ", others.Take(5).Select(place => $"{place.File.Shown}:{place.Element.Line}" + (ProjectXml.ConditionOf(place.Element) is { } condition ? $" ({condition})" : "")))}"
				+ (others.Count > 5 ? $" and {others.Count - 5} more" : "") + $", not changed. {then}");
	}
	
	// A file other than the project's own is every project's below it.
	static void NoteShared(Planned plan, Loaded file, Loaded? primary)
	{
		if(primary is not null && file != primary && !plan.Cautions.Any(caution => caution.Contains($"'{file.Shown}'", StringComparison.Ordinal)))
			plan.Cautions.Add($"The change is in '{file.Shown}', which other projects may take too.");
	}
	
	// An element's text set: between its tags, or with tags for one written without content.
	static ProjectXml.Edit Content(Loaded file, ProjectXml.Element element, string value)
	{
		if(!element.SelfClosing)
			
			return new(element.OpenEnd, element.ContentEnd - element.OpenEnd, ProjectXml.EscapeText(value));
		
		// From the slash, and the blanks before it, to the end.
		var slash = element.OpenEnd - 2;
		
		while(slash > element.NameEnd && char.IsWhiteSpace(file.Text[slash - 1]))
			slash--;
		
		return new(slash, element.End - slash, $">{ProjectXml.EscapeText(value)}</{element.Written}>");
	}
	
	static void SetProperty(Planned plan, List<Loaded> files, Loaded? primary, Loaded? only, string name, string value, string? condition)
	{
		List<Place> all = [..files.SelectMany(file => file.Xml.In("PropertyGroup", name).Select(element => new Place(file, element)))];
		
		var (chosen, several) = Select(all, condition, only, primary, every: false);
		
		if(several) {
			
			plan.Stop = SeveralError($"The property '{name}' is set", chosen, whole: true);
			
			return;
		}
		
		const string Evaluated = "Which of them a build takes is MSBuild's to say: roslyn_get_project_info with properties gives the evaluated value.";
		
		if(chosen is [var place]) {
			
			var element = place.Element;
			
			if(element.Children.Count > 0) {
				
				plan.Stop = new ErrorResult($"'{name}' at {place.File.Shown}:{element.Line} holds elements, not a value.", "Make the change as text, with roslyn_replace_in_file.");
				
				return;
			}
			
			if(element.SelfClosing || element.Value != value) {
				
				plan.Add(place.File, Content(place.File, element, value));
				plan.Note(place.File, element, name, $"'{Cut(element.Value)}' → '{Cut(value)}'");
				NoteShared(plan, place.File, primary);
			}
			
			NoteOthers(plan, all, chosen, "set", Evaluated);
			
			return;
		}
		
		if((only ?? primary) is not { } target) {
			
			plan.Stop = new ErrorResult(
				$"No file of the solution sets '{name}'" + (condition is null ? "" : " under that condition") + ", and a solution does not say which file a new element goes into.",
				"Name the project with projectPath, or the file with filePath (e.g. 'Directory.Build.props').");
			
			return;
		}
		
		if(target.Xml.Add("PropertyGroup", condition, $"<{name}>{ProjectXml.EscapeText(value)}</{name}>", beside: null) is not { } added) {
			
			plan.Stop = NoPlace(target);
			
			return;
		}
		
		plan.Add(target, added);
		plan.Changes.Add(new(target.Shown, null, name, $"added with '{Cut(value)}'") { Condition = condition });
		NoteShared(plan, target, primary);
		NoteOthers(plan, all, [], "set", Evaluated);
	}
	
	static ErrorResult NoPlace(Loaded file)
		=> new($"'{file.Shown}' has no content to add an element to (its root element is written without an end tag).", "Make the change as text, with roslyn_replace_in_file.");
	
	static void RemoveProperty(Planned plan, List<Loaded> files, Loaded? primary, Loaded? only, string name, string? condition)
	{
		List<Place> all = [..files.SelectMany(file => file.Xml.In("PropertyGroup", name).Select(element => new Place(file, element)))];
		
		var (chosen, several) = Select(all, condition, only, primary, every: false);
		
		if(several) {
			
			plan.Stop = SeveralError($"The property '{name}' is set", chosen, whole: true);
			
			return;
		}
		
		if(chosen is not [var place]) {
			
			plan.Stop = new ErrorResult(
				$"No element sets '{name}'" + (condition is null && only is null ? "" : " in the file or under the condition named") + $" ({files.Count} file(s) looked at).",
				all.Count > 0
					? $"It is set in {string.Join(", ", all.Take(5).Select(one => $"{one.File.Shown}:{one.Element.Line}"))}."
					: "A property the SDK or a package sets is in no file of the project: set_property with another value overrides it.");
			
			return;
		}
		
		plan.Add(place.File, place.File.Xml.Remove(place.Element));
		plan.Note(place.File, place.Element, name, $"removed (was '{Cut(place.Element.Value)}')");
		NoteShared(plan, place.File, primary);
		NoteOthers(plan, all, chosen, "set", "The property still has the value those give it.");
	}
	
	// The elements that declare an item: by Include, and for a change of metadata by Update too.
	static List<Place> Items(List<Loaded> files, string type, string include, bool withUpdate)
		=> [..files.SelectMany(file => file.Xml.In("ItemGroup", type)
			.Where(element => ProjectXml.Includes(element["Include"]).Any(one => ProjectXml.SameInclude(one, include))
				|| withUpdate && ProjectXml.Includes(element["Update"]).Any(one => ProjectXml.SameInclude(one, include)))
			.Select(element => new Place(file, element)))]
	;
	
	static bool Is(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);
	
	static void SetItem(Planned plan, List<Loaded> files, Loaded? primary, Loaded? only, string type, string include, Dictionary<string, string?> metadata, string? condition)
	{
		var all   = Items(files, type, include, withUpdate: true);
		var every = primary is null && only is null;
		
		var (chosen, several) = Select(all, condition, only, primary, every);
		
		if(several) {
			
			plan.Stop = SeveralError($"The {type} '{include}' is declared", chosen, whole: false);
			
			return;
		}
		
		// A package's version is pinned in Directory.Packages.props where a repository manages
		// its versions centrally: the reference then names none, and the pin is what changes.
		// The file alone does not say that it does: the property that turns it on has to be set
		// in a file that was read, or a pin of this package be there.
		var version = Is(type, "PackageReference") ? metadata.FirstOrDefault(one => Is(one.Key, "Version")).Value : null;
		var pins    = version is null ? [] : Items(files, "PackageVersion", include, withUpdate: true);
		var props   = version is null ? null : files.FirstOrDefault(file => Is(Path.GetFileName(file.Path), "Directory.Packages.props"));
		var managed = pins.Count > 0 || files.Any(file => file.Xml.In("PropertyGroup", "ManagePackageVersionsCentrally").Any(element => Is(element.Value.Trim(), "true")));
		var central = managed ? props : null;
		var toPins  = false;
		
		// A project opts out of central management by setting the property to false in its own
		// file. The last setting without a condition is the one read: under a condition it
		// says nothing that text settles.
		static bool OptedOut(Loaded file) => file.Xml.In("PropertyGroup", "ManagePackageVersionsCentrally")
			.LastOrDefault(element => ProjectXml.ConditionOf(element) is null) is { } last && Is(last.Value.Trim(), "false");
		
		void NoteUnmanaged()
		{
			plan.VersionOnReference = true;
			
			if(props is not null && !managed)
				plan.Cautions.Add($"'{props.Shown}' is there, and no file that was read sets ManagePackageVersionsCentrally to true, so the version was written on the reference. Where central management is on after all, that is NU1008: pin the version with itemType 'PackageVersion' instead.");
		}
		
		// A file the call did not name is changed for the version: said, since filePath reads as the one file.
		void NoteOutside(Loaded file)
		{
			if(only is not null && file != only)
				plan.Cautions.Add($"filePath names '{only.Shown}', and the package's version is pinned in '{file.Shown}', which is changed for it.");
		}
		
		// The version set where it is pinned. A file pins a package once, or once per condition:
		// then the call's condition says which, and several that could be meant are an error as
		// for any other element. A condition that fits no pin was the reference's.
		bool Pin()
		{
			// Reached without pins only where a central file is there to take one.
			if(pins.Count == 0) {
				
				if(central!.Xml.Add("ItemGroup", null, $"<PackageVersion Include=\"{ProjectXml.EscapeAttribute(include)}\" Version=\"{ProjectXml.EscapeAttribute(version!)}\" />", beside: "PackageVersion") is not { } pinned) {
					
					plan.Stop = NoPlace(central);
					
					return false;
				}
				
				plan.Add(central, pinned);
				plan.Changes.Add(new(central.Shown, null, $"PackageVersion '{include}'", $"added with Version '{version}'"));
				NoteShared(plan, central, primary);
				NoteOutside(central);
				
				return true;
			}
			
			foreach(var inFile in pins.GroupBy(pin => pin.File)) {
				
				List<Place> ofFile = [..inFile];
				
				var (picked, unclear) = Select(ofFile, condition, null, null, every: false);
				
				if(picked.Count == 0)
					(picked, unclear) = Select(ofFile, null, null, null, every: false);
				
				if(unclear) {
					
					plan.Stop = SeveralError($"The version of '{include}' is pinned", picked, whole: false);
					
					return false;
				}
				
				if(!Metadata(plan, picked[0], "PackageVersion", include, [new("Version", version)], primary))
					
					return false;
				
				NoteOutside(inFile.Key);
			}
			
			return true;
		}
		
		// A condition that fits a pin and no reference is the pin's: the reference is declared, so
		// nothing is added under that condition, and the version is set on the pin it names.
		if(chosen.Count == 0 && all.Count > 0 && condition is not null && metadata.Count == 1 && pins.Any(pin => Under(pin.Element, condition))) {
			
			Pin();
			
			return;
		}
		
		if(chosen.Count == 0) {
			
			if(every) {
				
				if(pins.Count == 0) {
					
					plan.Stop = new ErrorResult(
						$"No project file of the solution declares the {type} '{include}' ({files.Count} file(s) looked at), and a solution does not say which project a new item goes into.",
						"Name the project with projectPath, or the file with filePath.");
					
					return;
				}
				
				toPins = true;
			}
			else {
				
				var target = (only ?? primary)!;
				
				// A reference written into the central file itself keeps its version.
				toPins = !OptedOut(target) && (pins.Count > 0 || central is not null && central != target);
				
				var attributes = string.Concat(metadata
					.Where(one => one.Value is not null && !(toPins && Is(one.Key, "Version")))
					.Select(one => $" {one.Key}=\"{ProjectXml.EscapeAttribute(one.Value!)}\""));
				
				if(target.Xml.Add("ItemGroup", condition, $"<{type} Include=\"{ProjectXml.EscapeAttribute(include)}\"{attributes} />", beside: type) is not { } added) {
					
					plan.Stop = NoPlace(target);
					
					return;
				}
				
				plan.Add(target, added);
				plan.Changes.Add(new(target.Shown, null, $"{type} '{include}'", "added") { Condition = condition });
				NoteShared(plan, target, primary);
				
				// Declared elsewhere, or under another condition, which the call's filePath or
				// condition set aside: the item is then declared twice where both apply.
				NoteOthers(plan, all, [], "declared", "Where one of those applies as well, the item is now declared twice.");
				
				if(!toPins && version is not null)
					NoteUnmanaged();
			}
		}
		else {
			
			foreach(var place in chosen) {
				
				IEnumerable<KeyValuePair<string, string?>> own = metadata;
				
				if(version is not null && !Has(place.Element, "Version")) {
					
					// A reference that overrides the central version says so by another name.
					if(Has(place.Element, "VersionOverride"))
						own = metadata.Select(one => Is(one.Key, "Version") ? new KeyValuePair<string, string?>("VersionOverride", one.Value) : one);
					
					// Under central management the version belongs in the central file, also
					// where no pin is there yet: on the reference it is an error (NU1008).
					else if(!OptedOut(place.File) && (pins.Count > 0 || central is not null && central != place.File)) {
						
						own    = metadata.Where(one => !Is(one.Key, "Version"));
						toPins = true;
					}
					else
						NoteUnmanaged();
				}
				
				if(!Metadata(plan, place, type, include, own, primary))
					
					return;
			}
			
			if(!every)
				NoteOthers(plan, all, chosen, "declared", "");
		}
		
		if(toPins)
			Pin();
	}
	
	static bool Has(ProjectXml.Element element, string metadata) => element.Find(metadata) is not null || element.Child(metadata) is not null;
	
	/// <summary>
	///     The metadata of one item element set as asked: an attribute's value, a child element's
	///     text, or a new attribute. False, with the plan stopped, for an element that declares
	///     several items at once, whose metadata is all of theirs.
	/// </summary>
	static bool Metadata(Planned plan, Place place, string type, string include, IEnumerable<KeyValuePair<string, string?>> metadata, Loaded? primary)
	{
		var (file, element) = (place.File, place.Element);
		
		if(ProjectXml.Includes(element["Include"] ?? element["Update"]).Length > 1) {
			
			plan.Stop = new ErrorResult(
				$"The element at {file.Shown}:{element.Line} declares '{include}' together with other items, and metadata set on it would be set on all of them.",
				"Make the change as text, with roslyn_replace_in_file: give the item an element of its own.");
			
			return false;
		}
		
		var added = new StringBuilder();
		var notes = new List<string>();
		
		foreach(var (key, value) in metadata) {
			
			if(element.Find(key) is { } attribute) {
				
				if(value is null) {
					
					// With the blanks before it.
					var start = attribute.NameStart;
					
					while(start > element.NameEnd && char.IsWhiteSpace(file.Text[start - 1]))
						start--;
					
					plan.Add(file, new(start, attribute.ValueEnd + 1 - start, ""));
					notes.Add($"{attribute.Name} removed (was '{Cut(attribute.Value)}')");
				}
				else if(attribute.Value != value) {
					
					plan.Add(file, new(attribute.ValueStart, attribute.ValueEnd - attribute.ValueStart, ProjectXml.EscapeAttribute(value, file.Text[attribute.ValueStart - 1])));
					notes.Add($"{attribute.Name} '{Cut(attribute.Value)}' → '{Cut(value)}'");
				}
			}
			else if(element.Child(key) is { } child) {
				
				if(value is null) {
					
					plan.Add(file, file.Xml.Remove(child));
					notes.Add($"{child.Name} removed (was '{Cut(child.Value)}')");
				}
				else if(child.SelfClosing || child.Value != value) {
					
					plan.Add(file, Content(file, child, value));
					notes.Add($"{child.Name} '{Cut(child.Value)}' → '{Cut(value)}'");
				}
			}
			else if(value is not null) {
				
				added.Append($" {key}=\"{ProjectXml.EscapeAttribute(value)}\"");
				notes.Add($"{key} '{Cut(value)}' added");
			}
		}
		
		// New attributes behind the last one the element has.
		if(added.Length > 0)
			plan.Add(file, new(element.Attributes.Count > 0 ? element.Attributes.Max(one => one.ValueEnd) + 1 : element.NameEnd, 0, added.ToString()));
		
		if(notes.Count > 0) {
			
			plan.Note(file, element, $"{type} '{include}'", string.Join(", ", notes));
			NoteShared(plan, file, primary);
		}
		
		return true;
	}
	
	static void RemoveItem(Planned plan, List<Loaded> files, Loaded? primary, Loaded? only, string type, string include, string? condition)
	{
		var all = Items(files, type, include, withUpdate: false);
		
		var (chosen, several) = Select(all, condition, only, primary, every: false);
		
		if(several) {
			
			plan.Stop = SeveralError($"The {type} '{include}' is declared", chosen, whole: false);
			
			return;
		}
		
		if(chosen is not [var place]) {
			
			plan.Stop = new ErrorResult(
				$"No element declares the {type} '{include}'" + (condition is null && only is null ? "" : " in the file or under the condition named") + $" ({files.Count} file(s) looked at).",
				all.Count > 0
					? $"It is declared in {string.Join(", ", all.Take(5).Select(one => $"{one.File.Shown}:{one.Element.Line}"))}."
					: $"An item that comes from a glob or from the SDK (every .cs file is a Compile item) is in no file: it is taken out with an element of its own, <{type} Remove=\"{include}\" />, written as text with roslyn_replace_in_file.");
			
			return;
		}
		
		var (file, element) = (place.File, place.Element);
		
		// One of several items of one element: the element stays for the others.
		if(element.Find("Include") is { } named && ProjectXml.Includes(named.Value) is { Length: > 1 } together) {
			
			var rest = string.Join(";", together.Where(one => !ProjectXml.SameInclude(one, include)));
			
			plan.Add(file, new(named.ValueStart, named.ValueEnd - named.ValueStart, ProjectXml.EscapeAttribute(rest, file.Text[named.ValueStart - 1])));
			plan.Note(file, element, $"{type} '{include}'", $"removed from Include, which is now '{Cut(rest)}'");
		}
		else {
			
			plan.Add(file, file.Xml.Remove(element));
			plan.Note(file, element, $"{type} '{include}'", "removed");
		}
		
		NoteShared(plan, file, primary);
		NoteOthers(plan, all, chosen, "declared", "");
		
		if(Is(type, "PackageReference") && Items(files, "PackageVersion", include, withUpdate: false) is [var pin, ..])
			plan.Cautions.Add($"Its version is still pinned at {pin.File.Shown}:{pin.Element.Line}, for the other projects that reference it: remove_item with itemType 'PackageVersion' takes the pin out.");
	}
}
