using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace ClarionAssistant.Services
{
    /// <summary>
    /// JSON-RPC 2.0 message types for MCP protocol.
    /// Uses JavaScriptSerializer (.NET 4.0 built-in via System.Web).
    /// </summary>
    public static class McpJsonRpc
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue
        };

        #region Deserialization

        /// <summary>
        /// Parse a JSON-RPC request from a JSON string.
        /// </summary>
        public static JsonRpcRequest ParseRequest(string json)
        {
            var dict = Serializer.Deserialize<Dictionary<string, object>>(json);
            var request = new JsonRpcRequest();

            if (dict.ContainsKey("jsonrpc")) request.JsonRpc = dict["jsonrpc"] as string;
            if (dict.ContainsKey("id")) request.Id = dict["id"];
            if (dict.ContainsKey("method")) request.Method = dict["method"] as string;
            if (dict.ContainsKey("params")) request.Params = dict["params"] as Dictionary<string, object>;

            return request;
        }

        #endregion

        #region Serialization

        /// <summary>
        /// Serialize a JSON-RPC success response.
        /// </summary>
        public static string SerializeResponse(object id, object result)
        {
            var response = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "result", result }
            };
            return Serializer.Serialize(response);
        }

        /// <summary>
        /// Serialize a JSON-RPC error response.
        /// </summary>
        public static string SerializeError(object id, int code, string message, object data = null)
        {
            var error = new Dictionary<string, object>
            {
                { "code", code },
                { "message", message }
            };
            if (data != null) error["data"] = data;

            var response = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "error", error }
            };
            return Serializer.Serialize(response);
        }

        /// <summary>
        /// Serialize any object to JSON.
        /// </summary>
        public static string Serialize(object obj)
        {
            return Serializer.Serialize(obj);
        }

        /// <summary>
        /// Deserialize JSON to a dictionary.
        /// </summary>
        public static Dictionary<string, object> Deserialize(string json)
        {
            return Serializer.Deserialize<Dictionary<string, object>>(json);
        }

        /// <summary>
        /// Safely get a string value from a params dictionary.
        /// </summary>
        public static string GetString(Dictionary<string, object> dict, string key, string defaultValue = null)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
                return dict[key].ToString();
            return defaultValue;
        }

        /// <summary>
        /// Safely get an int value from a params dictionary.
        /// </summary>
        public static int GetInt(Dictionary<string, object> dict, string key, int defaultValue = 0)
        {
            if (dict != null && dict.ContainsKey(key) && dict[key] != null)
            {
                int result;
                if (int.TryParse(dict[key].ToString(), out result))
                    return result;
            }
            return defaultValue;
        }

        #endregion

        #region MCP Protocol Helpers

        /// <summary>
        /// Build an MCP initialize result with server info and capabilities.
        /// </summary>
        public static object BuildInitializeResult(string serverName, string serverVersion)
        {
            return BuildInitializeResult(serverName, serverVersion, null);
        }

        /// <summary>
        /// As above, with the MCP "instructions" the client hands the model (e1df6c2e pipeline run 3: the standalone
        /// server's downgrade WARNING, which stderr and a tool field left unread). Omitted when empty.
        /// </summary>
        public static object BuildInitializeResult(string serverName, string serverVersion, string instructions)
        {
            var result = BuildInitializeResultCore(serverName, serverVersion);
            if (!string.IsNullOrEmpty(instructions)) result["instructions"] = instructions;
            return result;
        }

        private static Dictionary<string, object> BuildInitializeResultCore(string serverName, string serverVersion)
        {
            return new Dictionary<string, object>
            {
                { "protocolVersion", "2025-03-26" },
                { "capabilities", new Dictionary<string, object>
                    {
                        { "tools", new Dictionary<string, object>() }
                    }
                },
                { "serverInfo", new Dictionary<string, object>
                    {
                        { "name", serverName },
                        { "version", serverVersion }
                    }
                }
            };
        }

        /// <summary>
        /// Build a tool definition for the tools/list response.
        /// </summary>
        public static Dictionary<string, object> BuildToolDefinition(
            string name, string description, Dictionary<string, object> inputSchema)
        {
            return new Dictionary<string, object>
            {
                { "name", name },
                { "description", description },
                { "inputSchema", inputSchema ?? new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>() }
                    }
                }
            };
        }

        /// <summary>
        /// Build a tool call result (success).
        /// </summary>
        public static object BuildToolResult(string text, bool isError = false)
        {
            return new Dictionary<string, object>
            {
                { "content", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "type", "text" },
                            { "text", text }
                        }
                    }
                },
                { "isError", isError }
            };
        }

        /// <summary>
        /// Build a JSON schema for tool input with string properties.
        /// </summary>
        public static Dictionary<string, object> BuildSchema(
            Dictionary<string, string> properties,
            string[] required = null)
        {
            var props = new Dictionary<string, object>();
            var requiredList = required != null ? new List<string>(required) : new List<string>();

            foreach (var kv in properties)
            {
                string key = kv.Key;
                if (key.EndsWith("?"))
                {
                    // Trailing '?' marks the property as optional — strip it from the key
                    key = key.Substring(0, key.Length - 1);
                }
                else if (required == null)
                {
                    // No explicit required array: keys without '?' are required
                    requiredList.Add(key);
                }

                props[key] = new Dictionary<string, object>
                {
                    { "type", "string" },
                    { "description", kv.Value }
                };
            }

            var schema = new Dictionary<string, object>
            {
                { "type", "object" },
                { "properties", props }
            };

            if (requiredList.Count > 0)
                schema["required"] = requiredList.ToArray();

            return schema;
        }

        /// <summary>
        /// A call that LACKS a required argument and CARRIES an argument the tool does not take is a misnamed
        /// argument: read_file called with file_path instead of path. Nothing validated tools/call arguments against
        /// the schema, so the handler read an empty path and the path policy refused it as "the path is empty ...
        /// cannot be overridden", which sent the agent to its own Read tool instead of back to read_file with the
        /// right name. Returns the refusal text (nothing is run), or null to run the call as before.
        ///
        /// DELIBERATELY NARROW: a missing required argument ALONE is not refused. BuildSchema marks every key without
        /// '?' required, clients do not enforce "required", and some handlers treat such a key as optional, so a call
        /// that omits one works today and must keep working. Extra arguments alone are ignored, as before.
        /// For the same reason the text states only what the call lacked and carried, never that a name is required:
        /// on a schema without an explicit required list, "required" includes alternatives (app_path / project_path)
        /// and keys with defaults, and claiming them required would push the agent to invent values.
        /// </summary>
        public static string MisnamedArgumentRefusal(string toolName, Dictionary<string, object> inputSchema,
            Dictionary<string, object> arguments)
        {
            if (inputSchema == null) return null;
            object propsObj;
            var props = inputSchema.TryGetValue("properties", out propsObj) ? propsObj as Dictionary<string, object> : null;
            object reqObj;
            var required = inputSchema.TryGetValue("required", out reqObj) ? reqObj as System.Collections.IEnumerable : null;
            if (props == null || required == null) return null;
            if (arguments == null) arguments = new Dictionary<string, object>();

            var missing = new List<string>();
            foreach (var r in required)
            {
                string key = r as string;
                object value;
                if (key != null && (!arguments.TryGetValue(key, out value) || value == null)) missing.Add(key);
            }
            var unknown = new List<string>();
            foreach (var key in arguments.Keys)
                if (!props.ContainsKey(key)) unknown.Add(key);
            if (missing.Count == 0 || unknown.Count == 0) return null;

            string text = "Error: " + toolName + " does not take " + (unknown.Count == 1 ? "the argument " : "the arguments ")
                + Quoted(unknown) + ", and was called without " + Quoted(missing) + ". Nothing was run.";
            if (missing.Count == 1 && unknown.Count == 1)
                text += " Use '" + missing[0] + "' instead of '" + unknown[0] + "'.";
            return text + " The arguments " + toolName + " takes: " + Quoted(new List<string>(props.Keys)) + ".";
        }

        private static string Quoted(List<string> names)
        {
            return "'" + string.Join("', '", names.ToArray()) + "'";
        }

        #endregion
    }

    /// <summary>
    /// Represents a JSON-RPC 2.0 request message.
    /// </summary>
    public class JsonRpcRequest
    {
        public string JsonRpc { get; set; }
        public object Id { get; set; }
        public string Method { get; set; }
        public Dictionary<string, object> Params { get; set; }

        public bool IsNotification { get { return Id == null; } }
    }
}
