using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynMcp.Tools;

internal abstract partial class RoslynMcpTool
{
	/// <summary>
	///     The arguments of a call that its tool has no parameter for (#634). The SDK binds the
	///     parameters it knows and drops the rest without a word, so a misspelled <c>dryRun</c> wrote
	///     the file and a parameter of a newer build read as if it had been honoured.
	/// </summary>
	/// <param name="Names">The unknown names, as the call spelled them (capped).</param>
	/// <param name="Text">One sentence per name, with the nearest parameter where there is one.</param>
	/// <param name="ReadOnly">
	///     Whether the tool only reads. Such a call is answered with <paramref name="Text"/> as a
	///     caution; a call of any other tool is refused before the tool runs, since a caution after a
	///     write comes too late.
	/// </param>
	internal sealed record UnknownArguments(string[] Names, string Text, bool ReadOnly);
	
	// ItemNames: for a parameter that is a list of objects (the edits of roslyn_multi_edit), the
	// names an entry may have. A misspelled name in an entry is dropped as one at the top is.
	// A list of objects inside an entry is there too, as 'edits[].patch'.
	sealed record ToolParameters(string[] Names, bool ReadOnly, Dictionary<string, string[]> ItemNames);
	
	// A tool's parameters never change while the process runs.
	static readonly ConcurrentDictionary<string, ToolParameters?> parametersByTool = new(StringComparer.Ordinal);
	
	// A name comes from the caller and goes into the answer and the log.
	const int MaxUnknownNames      = 5;
	const int MaxUnknownNameLength = 60;
	const int MaxEntriesNamed      = 5;
	
	/// <summary>
	///     Compares the names of a call's arguments with the input schema of the tool it matched.
	///     Ordinal, as the SDK binds them: <c>FilePath</c> is not <c>filePath</c>. Null when every
	///     argument is a parameter, and when the schema cannot be read: a check that cannot be made
	///     refuses nothing.
	/// </summary>
	static UnknownArguments? UnknownArgumentsOf(RequestContext<CallToolRequestParams> request)
	{
		if(request.Params?.Arguments is not { Count: > 0 } arguments || request.MatchedPrimitive is not McpServerTool tool)
			return null;
		
		var name = tool.ProtocolTool.Name;
		
		if(parametersByTool.GetOrAdd(name, static (_, tool) => ParametersOf(tool), tool) is not { } parameters)
			return null;
		
		// Name: the unknown name. List: the list parameter whose entries have it, null for an
		// argument of the call. Known: the names it could have been. Entries: where it was, by
		// position from 1, so that one name in every entry of a batch is one sentence.
		List<(string Name, string? List, string[] Known, List<int> Entries)>? unknown = null;
		
		foreach(var (argument, value) in arguments) {
			
			if(Array.IndexOf(parameters.Names, argument) < 0)
				(unknown ??= []).Add((argument, null, parameters.Names, []));
			
			else if(value.ValueKind == JsonValueKind.Array && parameters.ItemNames.TryGetValue(argument, out var itemNames)) {
				
				var position = 0;
				
				foreach(var item in value.EnumerateArray()) {
					
					position++;
					
					if(item.ValueKind != JsonValueKind.Object)
						continue;
					
					// Without regard to case, unlike the arguments themselves: an entry is
					// deserialized with the web defaults, which bind 'FilePath' to filePath.
					foreach(var property in item.EnumerateObject()) {
						
						if(itemNames.FirstOrDefault(known => known.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) is not { } itemName) {
							
							Note(property.Name, argument, itemNames);
							
							continue;
						}
						
						// A list of objects inside an entry (the patch of an edit, #674) is read the
						// same way: a misspelled 'with' there bound as none, and the text was removed.
						var inner = $"{argument}[].{itemName}";
						
						if(property.Value.ValueKind != JsonValueKind.Array || !parameters.ItemNames.TryGetValue(inner, out var innerNames))
							continue;
						
						foreach(var nested in property.Value.EnumerateArray())
							if(nested.ValueKind == JsonValueKind.Object)
								foreach(var innerProperty in nested.EnumerateObject())
									if(!innerNames.Contains(innerProperty.Name, StringComparer.OrdinalIgnoreCase))
										Note(innerProperty.Name, inner, innerNames);
					}
					
					// The entry is the one of the outer list, also for a name inside a list of its own.
					void Note(string unknownName, string list, string[] known)
					{
						var seen = (unknown ??= []).FindIndex(u => u.List == list && u.Name == unknownName);
						
						if(seen < 0)
							unknown.Add((unknownName, list, known, [position]));
						else if(!unknown[seen].Entries.Contains(position))
							unknown[seen].Entries.Add(position);
					}
				}
			}
		}
		
		if(unknown is null)
			return null;
		
		var text = new StringBuilder();
		
		foreach(var (argument, list, known, entries) in unknown.Take(MaxUnknownNames)) {
			
			if(text.Length > 0)
				text.Append(' ');
			
			text.Append('\'').Append(Cap(argument, MaxUnknownNameLength)).Append("' is no parameter of ");
			
			if(list is null)
				text.Append(name);
			else {
				
				text.Append("an entry of ").Append(list).Append(entries.Count == 1 ? " (entry " : " (entries ").AppendJoin(", ", entries.Take(MaxEntriesNamed));
				
				if(entries.Count > MaxEntriesNamed)
					text.Append(" and ").Append(entries.Count - MaxEntriesNamed).Append(" more");
				
				text.Append(')');
			}
			
			if(parameters.ReadOnly)
				text.Append(" and was ignored");
			
			text.Append(Nearest(argument, known) is { } near ? $"; did you mean '{near}'?" : ".");
		}
		
		if(unknown.Count > MaxUnknownNames)
			text.Append($" {unknown.Count - MaxUnknownNames} more argument(s) are no parameters either.");
		
		if(!parameters.ReadOnly) {
			
			text.Append(" Nothing was run: a tool that writes is not run with an argument it does not know.");
			
			// The names of the level each unknown name was at, each level once.
			if(unknown.Any(u => u.List is null))
				text.Append($" Parameters: {string.Join(", ", parameters.Names)}.");
			
			foreach(var list in unknown.Where(u => u.List is not null).Select(u => u.List!).Distinct(StringComparer.Ordinal))
				text.Append($" An entry of {list} takes: {string.Join(", ", parameters.ItemNames[list])}.");
		}
		
		return new UnknownArguments([..unknown.Take(MaxUnknownNames).Select(argument => Cap(argument.Name, MaxUnknownNameLength))], text.ToString(), parameters.ReadOnly);
	}
	
	static ToolParameters? ParametersOf(McpServerTool tool)
	{
		var schema = tool.ProtocolTool.InputSchema;
		
		if(schema.ValueKind != JsonValueKind.Object)
			return null;
		
		// A tool without parameters has a schema without properties: every argument is unknown.
		string[] names = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
			? [..properties.EnumerateObject().Select(property => property.Name)]
			: [];
		
		var itemNames = new Dictionary<string, string[]>(StringComparer.Ordinal);
		
		if(names.Length > 0)
			foreach(var property in properties.EnumerateObject())
				if(property.Value.ValueKind == JsonValueKind.Object
					&& property.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object
					&& items.TryGetProperty("properties", out var itemProperties) && itemProperties.ValueKind == JsonValueKind.Object)
				{
					itemNames[property.Name] = [..itemProperties.EnumerateObject().Select(item => item.Name)];
					
					// One level further: a list of objects that an entry holds.
					foreach(var item in itemProperties.EnumerateObject())
						if(item.Value.ValueKind == JsonValueKind.Object
							&& item.Value.TryGetProperty("items", out var inner) && inner.ValueKind == JsonValueKind.Object
							&& inner.TryGetProperty("properties", out var innerProperties) && innerProperties.ValueKind == JsonValueKind.Object)
							itemNames[$"{property.Name}[].{item.Name}"] = [..innerProperties.EnumerateObject().Select(innerItem => innerItem.Name)];
				}
		
		return new ToolParameters(names, tool.ProtocolTool.Annotations?.ReadOnlyHint == true, itemNames);
	}
	
	/// <summary>
	///     The parameter an unknown name most likely stands for: the same name in another case or
	///     with separators (<c>file_path</c>, <c>FilePath</c>), else the one a third of its length
	///     or fewer edits away, else the only one that contains it or is contained in it, where the
	///     shorter of the two is four characters or more and half the longer: every name with
	///     "op" in it is not <c>op</c>. Null when nothing is near, since a guess that is wrong
	///     sends the next call astray.
	/// </summary>
	static string? Nearest(string name, string[] parameters)
	{
		var plain = Plain(name);
		
		if(plain.Length == 0)
			return null;
		
		string? best         = null;
		var     bestDistance = int.MaxValue;
		var     tied         = false;
		
		foreach(var parameter in parameters) {
			
			var candidate = Plain(parameter);
			
			if(candidate == plain)
				return parameter;
			
			var distance = EditDistance(plain, candidate);
			
			if(distance < bestDistance)
				(best, bestDistance, tied) = (parameter, distance, false);
			else if(distance == bestDistance)
				tied = true;
		}
		
		if(best is not null && !tied && plain.Length >= 3 && bestDistance <= Math.Max(1, plain.Length / 3))
			return best;
		
		string? holding = null;
		
		foreach(var parameter in parameters) {
			
			var candidate = Plain(parameter);
			
			var (shorter, longer) = candidate.Length <= plain.Length ? (candidate, plain) : (plain, candidate);
			
			if(shorter.Length < 4 || shorter.Length * 2 < longer.Length || !longer.Contains(shorter, StringComparison.Ordinal))
				continue;
			
			if(holding is not null)
				return null;
			
			holding = parameter;
		}
		
		return holding;
	}
	
	static string Plain(string name)
	{
		// Longer than any parameter: not worth comparing, and the caller chose its length.
		if(name.Length > 2 * MaxUnknownNameLength)
			return "";
		
		var plain = new StringBuilder(name.Length);
		
		foreach(var c in name)
			if(c is not ('_' or '-' or ' '))
				plain.Append(char.ToLowerInvariant(c));
		
		return plain.ToString();
	}
	
	static int EditDistance(string a, string b)
	{
		Span<int> previous = stackalloc int[b.Length + 1];
		Span<int> current  = stackalloc int[b.Length + 1];
		
		for(var j = 0; j <= b.Length; j++)
			previous[j] = j;
		
		for(var i = 1; i <= a.Length; i++) {
			
			current[0] = i;
			
			for(var j = 1; j <= b.Length; j++)
				current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
			
			var swap = previous;
			previous = current;
			current  = swap;
		}
		
		return previous[b.Length];
	}
	
	/// <summary>
	///     The answer of a call that was not run for its unknown arguments, in the shape of every
	///     other error of a tool, and its log entry: no scope was opened for it.
	/// </summary>
	static CallToolResult RefuseUnknownArguments(RequestContext<CallToolRequestParams> request, UnknownArguments unknown, long elapsedMs)
	{
		var text = JsonSerializer.Serialize(new ErrorResult("unknown_argument", unknown.Text), RoslynMcpJson.Header);
		
		if(request.Services?.GetService(typeof(FileLogger)) is FileLogger log)
			log.LogTool(request.Params?.Name ?? "unknown", elapsedMs, false, true, text.Length / 4, null,
				$"unknown argument(s), not run: {string.Join(", ", unknown.Names)}", null, text, DescribeArguments(request.Params));
		
		return new CallToolResult { Content = [new TextContentBlock { Text = text }] };
	}
}
