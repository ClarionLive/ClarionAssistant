using System;
using System.Data.SQLite;

namespace ClarionAssistant.Services
{
    /// <summary>
    /// Limits a SQLite connection that runs SQL the caller wrote (query_codegraph, query_schema, query_traces).
    ///
    /// That SQL is one command text and may hold several statements, and a read-only connection does not stop
    /// statements that reach other files:
    ///   - ATTACH DATABASE '&lt;path&gt;' reads any SQLite file, past the db_path path-policy gate, and
    ///     VACUUM INTO '&lt;path&gt;' writes a copy of the database anywhere (it attaches the target internally).
    ///     "PRAGMA foreign_keys = OFF; ATTACH ...; SELECT ..." passes the tools' SELECT/WITH/PRAGMA prefix check.
    ///     Both are stopped by allowing no attached databases.
    ///   - PRAGMA temp_store_directory / data_store_directory check the folder they are given (on a UNC path an SMB
    ///     connection) and change it for the whole process. Both are denied.
    /// Plain SELECT, WITH (RECURSIVE), FTS5 and the reading pragmas (table_info, user_version, ...) are unaffected.
    /// </summary>
    public static class CallerSqlGuard
    {
        public static void Apply(SQLiteConnection conn)
        {
            conn.SetLimitOption(SQLiteLimitOpsEnum.SQLITE_LIMIT_ATTACHED, 0);
            conn.Authorize += DenyDirectoryPragmas;
        }

        private static void DenyDirectoryPragmas(object sender, AuthorizerEventArgs e)
        {
            if (e.ActionCode != SQLiteAuthorizerActionCode.Pragma) return;
            string name = e.Argument1 ?? "";
            if (name.Equals("temp_store_directory", StringComparison.OrdinalIgnoreCase)
                || name.Equals("data_store_directory", StringComparison.OrdinalIgnoreCase))
                e.ReturnCode = SQLiteAuthorizerReturnCode.Deny;
        }
    }
}
