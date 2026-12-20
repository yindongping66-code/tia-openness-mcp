using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Fail-closed SCL declaration parsing for generate_from_scl.
    ///
    /// The v0.1 regex matched declaration keywords inside comments and string
    /// literals and missed quoted names, so overwrite protection could be
    /// bypassed or misfire. This parser first blanks out // line comments,
    /// (* *) block comments (nesting-aware) and '...' string literals while
    /// preserving offsets/newlines, keeps "..." quoted identifiers intact, and
    /// then requires every declaration keyword at line start to parse as a
    /// well-formed declaration. Anything ambiguous is a validation error:
    /// generation must never proceed on a guess about which blocks it creates.
    /// </summary>
    internal static class SclParser
    {
        internal sealed class Decl
        {
            public string Kind; // FUNCTION_BLOCK | FUNCTION | ORGANIZATION_BLOCK | DATA_BLOCK | TYPE
            public string Name;
            public bool IsType { get { return Kind == "TYPE"; } }
        }

        private static readonly Regex DeclRegex = new Regex(
            @"(?im)^[ \t]*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)[ \t]+(?:""([^""\r\n]+)""|([A-Za-z_][A-Za-z0-9_]*))",
            RegexOptions.Compiled, TimeSpan.FromSeconds(2));

        private static readonly Regex KeywordAtLineStart = new Regex(
            @"(?im)^[ \t]*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\b",
            RegexOptions.Compiled, TimeSpan.FromSeconds(2));

        private static readonly Regex SafetyMarker = new Regex(
            @"(?i)\b(SAFETY|F_SCL|F_LAD|F_FBD)\b",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        /// <summary>Blank comments and single-quoted strings; keep quoted identifiers.</summary>
        public static string StripCommentsAndStrings(string scl)
        {
            var sb = new StringBuilder(scl.Length);
            int i = 0;
            int n = scl.Length;
            while (i < n)
            {
                char c = scl[i];
                char next = i + 1 < n ? scl[i + 1] : '\0';

                if (c == '/' && next == '/')
                {
                    while (i < n && scl[i] != '\n') { sb.Append(' '); i++; }
                    continue;
                }
                if (c == '(' && next == '*')
                {
                    int depth = 0;
                    bool closed = false;
                    while (i < n)
                    {
                        if (scl[i] == '(' && i + 1 < n && scl[i + 1] == '*')
                        {
                            depth++;
                            sb.Append("  ");
                            i += 2;
                            continue;
                        }
                        if (scl[i] == '*' && i + 1 < n && scl[i + 1] == ')')
                        {
                            depth--;
                            sb.Append("  ");
                            i += 2;
                            if (depth == 0) { closed = true; break; }
                            continue;
                        }
                        sb.Append(scl[i] == '\n' ? '\n' : ' ');
                        i++;
                    }
                    if (!closed)
                        throw WorkerException.Validation("SCL contains an unterminated (* *) block comment; refusing to guess declarations");
                    continue;
                }
                if (c == '\'')
                {
                    // String literal; '' is an escaped quote in SCL.
                    sb.Append(' ');
                    i++;
                    bool closed = false;
                    while (i < n)
                    {
                        if (scl[i] == '\'')
                        {
                            if (i + 1 < n && scl[i + 1] == '\'')
                            {
                                sb.Append("  ");
                                i += 2;
                                continue;
                            }
                            sb.Append(' ');
                            i++;
                            closed = true;
                            break;
                        }
                        if (scl[i] == '\n')
                            throw WorkerException.Validation("SCL contains an unterminated string literal; refusing to guess declarations");
                        sb.Append(' ');
                        i++;
                    }
                    if (!closed)
                        throw WorkerException.Validation("SCL contains an unterminated string literal; refusing to guess declarations");
                    continue;
                }
                if (c == '"')
                {
                    // Quoted identifier: keep verbatim so declaration names parse.
                    sb.Append(c);
                    i++;
                    bool closed = false;
                    while (i < n)
                    {
                        char q = scl[i];
                        if (q == '\n')
                            throw WorkerException.Validation("SCL contains an unterminated quoted identifier; refusing to guess declarations");
                        sb.Append(q);
                        i++;
                        if (q == '"') { closed = true; break; }
                    }
                    if (!closed)
                        throw WorkerException.Validation("SCL contains an unterminated quoted identifier; refusing to guess declarations");
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        public static List<Decl> ParseDeclarations(string scl)
        {
            string cleaned = StripCommentsAndStrings(scl);

            var keywordCount = 0;
            foreach (Match m in KeywordAtLineStart.Matches(cleaned)) keywordCount++;

            var decls = new List<Decl>();
            foreach (Match m in DeclRegex.Matches(cleaned))
            {
                string kind = m.Groups[1].Value.ToUpperInvariant();
                string name = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                name = name.Trim();
                if (name.Length == 0)
                    throw WorkerException.Validation("SCL " + kind + " declaration has an empty name");
                Guard.ValidateName(name, "declared " + kind + " name", 128);
                decls.Add(new Decl { Kind = kind, Name = name });
            }

            if (keywordCount != decls.Count)
                throw WorkerException.Validation(
                    "SCL contains " + keywordCount + " declaration keyword(s) at line start but only " +
                    decls.Count + " parsed as well-formed declarations; refusing to generate on an ambiguous source " +
                    "(check for malformed or unsupported declaration syntax)");

            if (decls.Count == 0)
                throw WorkerException.Validation(
                    "SCL contains no FUNCTION_BLOCK/FUNCTION/ORGANIZATION_BLOCK/DATA_BLOCK/TYPE declaration; refusing to generate");

            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in decls)
            {
                string prior;
                if (seen.TryGetValue(d.Name, out prior))
                    throw WorkerException.Validation(
                        "SCL declares '" + d.Name + "' more than once (" + prior + " and " + d.Kind +
                        "); duplicate declarations are refused before any mutation");
                seen[d.Name] = d.Kind;
            }
            return decls;
        }

        public static bool HasSafetyMarker(string scl)
        {
            try
            {
                string cleaned = StripCommentsAndStrings(scl);
                return SafetyMarker.IsMatch(cleaned);
            }
            catch (WorkerException) { return true; } // fail closed; parse step reports the real error
            catch (RegexMatchTimeoutException) { return true; }
        }
    }
}
