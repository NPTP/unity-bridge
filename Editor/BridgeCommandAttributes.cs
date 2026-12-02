using System;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Marks a static method as a bridge command. The method must look like
    /// <c>static Json Handler(Json args)</c>.
    /// <para>
    /// The attribute is public and the bridge assembly is auto referenced, so a project's own editor
    /// code can add commands to the surface the CLI and MCP client expose, without touching this package.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class BridgeCommandAttribute : Attribute
    {
        /// <summary>Dotted command name, for example <c>scene.open</c>.</summary>
        public string Name { get; }

        /// <summary>One line description, shown by command discovery and used as the MCP tool description.</summary>
        public string Summary { get; set; }

        /// <summary>
        /// False for a command that must not be marshalled onto the main thread, which is rare: only
        /// commands that read bridge state rather than Unity state can opt out.
        /// </summary>
        public bool MainThread { get; set; } = true;

        /// <summary>Default timeout in milliseconds when the caller does not pass one.</summary>
        public int TimeoutMilliseconds { get; set; } = 30000;

        /// <summary>True for a command that changes the project or Editor state.</summary>
        public bool Mutating { get; set; }

        public BridgeCommandAttribute(string name)
        {
            Name = name;
        }
    }

    /// <summary>Documents one argument of a bridge command, for discovery and MCP schema generation.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    public sealed class BridgeArgAttribute : Attribute
    {
        public string Name { get; }
        public string Summary { get; set; }

        /// <summary>One of string, number, integer, boolean, array, object.</summary>
        public string Type { get; set; } = "string";

        public bool Required { get; set; }

        /// <summary>Human readable default, shown in help. Not applied automatically.</summary>
        public string Default { get; set; }

        public BridgeArgAttribute(string name)
        {
            Name = name;
        }
    }
}
