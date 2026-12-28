using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using RoslynMcp.LogViewer;

class Program
{
	// Readable Unicode in SSE stream — em dashes, non-ASCII etc. pass through as-is.
	static readonly JsonSerializerOptions SseOptions = new() {
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};
	
	static string GetVersion() =>
		typeof(Program).Assembly
			.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
			?.InformationalVersion ?? "?"
	;
	
	// Tries up to maxAttempts consecutive ports starting from startPort; returns the first
	// one that accepts a bind. Throws if none are available.
	static int FindFreePort(int startPort, int maxAttempts = 10)
	{
		for(var port = startPort; port < startPort + maxAttempts; port++) {
			
			try {
				
				var probe = new TcpListener(IPAddress.Loopback, port);
				probe.Start();
				probe.Stop();
				
				return port;
			}
			catch(SocketException) { }
		}
		
		throw new InvalidOperationException(
			$"No free port found in range {startPort}–{startPort + maxAttempts - 1}."
		);
	}
	
	// Returns true only when the Origin header is present AND resolves to a loopback address.
	// Absent origin → false (used to require origin on POST; same-origin GETs omit Origin).
	static bool IsLoopbackOrigin(string? origin)
	{
		if(origin is null)
			
			return false;
		
		if(!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
			
			return false;
		
		var host = uri.Host;
		
		return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
			|| (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
	}
	
	
	static async Task Main(string[] args)
	{
		var envLogPath = Environment.GetEnvironmentVariable("ROSLYNMCP_LOG_PATH");
		
		// Single-file mode (explicit path).
		string? logPath  = null
		;
		string? watchDir     = null;
		var     watchPattern = "roslynmcp.*.log";
		
		if(args.Length > 0) {
			logPath = args[0];
		}
		else if(envLogPath is not null) {
			
			if(envLogPath.Length == 0) {
				
				Console.Error.WriteLine("RoslynMcp Log Viewer");
				Console.Error.WriteLine("ROSLYNMCP_LOG_PATH is set to an empty string, so logging is disabled.");
				Console.Error.WriteLine("Provide a log file path as an argument to view logs, e.g.:");
				Console.Error.WriteLine("    RoslynMcp.LogViewer.exe <path-to-log-file>");
				
				return;
			}
			
			// The variable is a base path: every server puts its process id before the extension
			// (ServerArgs.ResolvedLogPath), so the file it names never exists. Watch for the real ones.
			var basePath = Path.GetFullPath(envLogPath);
			
			watchDir     = Path.GetDirectoryName(basePath) ?? Directory.GetCurrentDirectory();
			watchPattern = $"{Path.GetFileNameWithoutExtension(basePath)}.*{Path.GetExtension(basePath)}";
		}
		else {
			
			// Directory-watch mode — LogTailer discovers the latest per-PID log and auto-
			// switches when a new RoslynMcp process starts (i.e. a new roslynmcp.*.log appears).
			watchDir = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				"RoslynMcp", "logs"
			);
		}
		
		Console.Error.WriteLine($"RoslynMcp Log Viewer {GetVersion()}");
		Console.Error.WriteLine($"Watching : {logPath ?? Path.Combine(watchDir!, watchPattern) + " (all matching)"}");
		
		var port = FindFreePort(5123);
		
		Console.Error.WriteLine($"Open     : http://localhost:{port}");
		
		var cts = new CancellationTokenSource();
		
		Console.CancelKeyPress += (_, e) => {
			
			e.Cancel = true;
			cts.Cancel();
		};
		
		var builder = WebApplication.CreateBuilder();
		
		builder.WebHost.UseUrls($"http://localhost:{port}");
		builder.Logging.ClearProviders();
		
		// No singleton LogTailer — each /logs/stream request constructs its own so the
		// per-file backlog cap (?tail=N) can vary between connections.
		var app = builder.Build();
		
		app.MapGet("/", (HttpContext ctx) => {
			
			ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
			ctx.Response.Headers.Pragma       = "no-cache";
			ctx.Response.Headers.Expires      = "0";
			
			return Results.Content(ViewerHtml.Page, "text/html; charset=utf-8");
		});
		
		app.MapPost("/shutdown", (HttpContext ctx, IHostApplicationLifetime lifetime) => {
			
			// Require a loopback Origin — absent header is rejected to prevent CSRF via
			// curl / non-browser clients that omit Origin entirely (VULN-003).
			var origin = ctx.Request.Headers.Origin.FirstOrDefault()
			;
			
			if(!IsLoopbackOrigin(origin))
				
				return Results.Forbid();
			
			lifetime.StopApplication();
			
			return Results.Ok("Shutting down…");
		});
		
		app.MapGet("/logs/stream", async (HttpContext ctx, IHostApplicationLifetime lifetime, CancellationToken ct) => {

			// Block cross-origin reads. Same-origin EventSource requests omit Origin, which
			// is fine — malicious cross-origin pages always include it (VULN-002).
			var origin = ctx.Request.Headers.Origin.FirstOrDefault()
			;

			if(origin is not null && !IsLoopbackOrigin(origin)) {

				ctx.Response.StatusCode = StatusCodes.Status403Forbidden;

				return;
			}

			// Per-file backlog cap — opt-in larger history via ?tail=N. Clamped to a sane
			// upper bound so a typo (?tail=100000) can't try to replay an unbounded history.
			var tail = ctx.Request.Query["tail"].FirstOrDefault() is {} raw
				&& int.TryParse(raw, out var parsed) && parsed > 0
					? Math.Clamp(parsed, 1, 10000)
					: LogTailerDefaults.DefaultTail;

			var tailer = logPath is not null
				? new LogTailer(logPath, tail)
				: new LogTailer(watchDir!, watchPattern, tail);

			ctx.Response.Headers.Append("Content-Type",      "text/event-stream; charset=utf-8");
			ctx.Response.Headers.Append("Cache-Control",     "no-cache");
			ctx.Response.Headers.Append("X-Accel-Buffering", "no");

			using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping, cts.Token);

			await foreach(var entry in tailer.TailAsync(linked.Token)) {

				var json = JsonSerializer.Serialize(entry, SseOptions);

				await ctx.Response.WriteAsync($"data: {json}\n\n", linked.Token);
				await ctx.Response.Body.FlushAsync(linked.Token);
			}
		});
		
		await app.RunAsync(cts.Token);
	}
}
