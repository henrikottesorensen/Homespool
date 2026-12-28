using System.Collections.Generic;

namespace Homespool.Host.Test;

/// <summary>One command <see cref="SeenCommands"/> heard, with the values it was run with.</summary>
internal sealed record SeenCommand(string Text, IReadOnlyDictionary<string, object?> Parameters);
