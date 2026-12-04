///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: DataTable.Select(filterExpression) and Select(filterExpression, sort) for the filters real callers write:
//   "Name = 'x'", "Id = 9", "A = 1 AND (B = '' OR B IS NULL)", sorted by "NodeLevel ASC".
// Assumptions: Single-writer access, like the rest of the library. The expression is parsed once per call into one
//   test per row; nothing is cached between calls.
// Design Considerations: A SMALL, CLOSED GRAMMAR, NOT AN EXPRESSION ENGINE. Supported:
//     column = | <> | < | <= | > | >= literal      literal: 'text' (a quote doubled inside), a number, TRUE, FALSE
//     column IS NULL, column IS NOT NULL
//     AND, OR, NOT and parentheses
//     sort: column [ASC | DESC], ... (a column name may be written [in brackets])
//   Anything else - LIKE, IN, functions, arithmetic, #dates#, comparing two columns - throws NotImplementedException
//   naming what is supported, so an unsupported filter fails loudly instead of matching the wrong rows.
//   SAME ANSWERS AS System.Data for the supported forms, and the compatibility tests run each filter on both:
//     - A String is compared ignoring case, kana type, width and trailing spaces, in the table's Locale (System.Data's
//       default, CaseSensitive = false - the only mode this library has).
//     - A literal is converted to the column's type once; a value that cannot be converted throws EvaluateException.
//       A number the column's type cannot hold exactly (2.5 against an Int32 column) is compared as a Decimal.
//     - A comparison with a null cell is unknown, not false: NOT (X = 1) does not match a row where X is null. AND, OR
//       and NOT combine unknowns exactly as System.Data's evaluator does, which is not textbook three-valued logic:
//         NOT unknown = unknown;
//         A AND B = false when A is false, unknown when A is unknown, otherwise B (so unknown AND false is unknown);
//         A OR B = true when A is true; otherwise unknown only when both are unknown, else whichever one is known
//         (so unknown OR false is false, and NOT (X = 1 OR Y = 2) matches a row where X is null and Y is 3).
//       A row is selected only when the whole filter is true.
//     - A blank filter selects every row. Deleted rows are never selected. A sort is stable, and null sorts first.
//     - WITHOUT A SORT, ROWS COME IN ROW ORDER - System.Data's documented order. System.Data itself often returns them
//       in the order of an index it builds over the filter's columns instead (so "Name <> 'x'" comes back sorted by
//       Name). For a filter of equalities ("GUID = 'x'", "A = 1 AND B = 'y'") every match has the same key and both
//       give row order; for anything else, code that needs an order must pass a sort.
//   Unknown column: EvaluateException. Malformed text: SyntaxErrorException. Both are the System.Data types.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Text;

namespace ColumnStore.Data
{
    /// <summary>
    /// The comparisons a filter can make between a column and a literal.
    /// </summary>
    internal enum FilterComparisonOperator
    {
        /// <summary>=</summary>
        Equal,
        /// <summary>&lt;&gt;</summary>
        NotEqual,
        /// <summary>&lt;</summary>
        LessThan,
        /// <summary>&lt;=</summary>
        LessThanOrEqual,
        /// <summary>&gt;</summary>
        GreaterThan,
        /// <summary>&gt;=</summary>
        GreaterThanOrEqual
    }

    /// <summary>
    /// Parses and runs the filter and sort of <see cref="DataTable.Select(String, String)"/>.
    /// </summary>
    internal sealed class DataTableFilter
    {
        #region Private Constants
        private const String SUPPORTED_FORMS = "Supported: column = | <> | < | <= | > | >= 'text', number, TRUE or FALSE; column IS [NOT] NULL; AND, OR, NOT and parentheses.";
        #endregion

        #region Private Members
        private readonly DataTable table;
        private readonly String expression;
        private readonly List<Token> tokens;
        private Int32 position;
        #endregion

        #region Constructor / Destructor
        private DataTableFilter(DataTable table, String expression)
        {
            this.table = table;
            this.expression = expression;
            this.tokens = Tokenize(expression);
            this.position = 0;
        }
        #endregion

        #region Internal Methods
        /// <summary>
        /// Returns the visible rows the filter selects, in the sort order.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="filterExpression">The filter; null or blank selects every row.</param>
        /// <param name="sort">The sort; null or blank keeps row order.</param>
        /// <returns>The selected rows.</returns>
        internal static DataRow[] Select(DataTable table, String filterExpression, String sort)
        {
            Func<Int32, Nullable<Boolean>> test = null;
            if (String.IsNullOrWhiteSpace(filterExpression) == false)
            {
                DataTableFilter filter = new DataTableFilter(table, filterExpression);
                test = filter.ParseWholeExpression();
            }
            Comparison<DataRow> order = String.IsNullOrWhiteSpace(sort) ? null : ParseSort(table, sort);
            List<DataRow> selected = new List<DataRow>();
            foreach (DataRow row in table.Rows)
            {
                if (test != null && test(row.RowIndex) != true) { continue; }
                selected.Add(row);
            }
            DataRow[] result = selected.ToArray();
            if (order != null) { Array.Sort(result, order); }
            return result;
        }

        /// <summary>
        /// Turns the result of comparing a cell with a literal into the answer for the operator.
        /// </summary>
        /// <param name="comparisonOperator">The comparison.</param>
        /// <param name="comparison">Negative, zero or positive, as from a comparer.</param>
        /// <returns>True when the comparison holds.</returns>
        internal static Boolean Matches(FilterComparisonOperator comparisonOperator, Int32 comparison)
        {
            switch (comparisonOperator)
            {
                case FilterComparisonOperator.Equal: return comparison == 0;
                case FilterComparisonOperator.NotEqual: return comparison != 0;
                case FilterComparisonOperator.LessThan: return comparison < 0;
                case FilterComparisonOperator.LessThanOrEqual: return comparison <= 0;
                case FilterComparisonOperator.GreaterThan: return comparison > 0;
                default: return comparison >= 0;
            }
        }

        /// <summary>
        /// The operator as written in a filter, for messages.
        /// </summary>
        /// <param name="comparisonOperator">The comparison.</param>
        /// <returns>Its symbol.</returns>
        internal static String Describe(FilterComparisonOperator comparisonOperator)
        {
            switch (comparisonOperator)
            {
                case FilterComparisonOperator.Equal: return "=";
                case FilterComparisonOperator.NotEqual: return "<>";
                case FilterComparisonOperator.LessThan: return "<";
                case FilterComparisonOperator.LessThanOrEqual: return "<=";
                case FilterComparisonOperator.GreaterThan: return ">";
                default: return ">=";
            }
        }
        #endregion

        #region Private Methods - Parsing
        // expression := or-expression, and nothing after it.
        private Func<Int32, Nullable<Boolean>> ParseWholeExpression()
        {
            Func<Int32, Nullable<Boolean>> test = ParseOr();
            if (this.position < this.tokens.Count) { throw SyntaxError($"unexpected '{this.tokens[this.position].Text}'"); }
            return test;
        }

        // or-expression := and-expression { OR and-expression }
        private Func<Int32, Nullable<Boolean>> ParseOr()
        {
            Func<Int32, Nullable<Boolean>> left = ParseAnd();
            while (IsKeyword("OR"))
            {
                this.position = this.position + 1;
                Func<Int32, Nullable<Boolean>> first = left;
                Func<Int32, Nullable<Boolean>> second = ParseAnd();
                left = rowIndex =>
                {
                    Nullable<Boolean> firstValue = first(rowIndex);
                    if (firstValue == true) { return true; }
                    Nullable<Boolean> secondValue = second(rowIndex);
                    if (firstValue == null) { return secondValue; }
                    return secondValue ?? firstValue;
                };
            }
            return left;
        }

        // and-expression := not-expression { AND not-expression }
        private Func<Int32, Nullable<Boolean>> ParseAnd()
        {
            Func<Int32, Nullable<Boolean>> left = ParseNot();
            while (IsKeyword("AND"))
            {
                this.position = this.position + 1;
                Func<Int32, Nullable<Boolean>> first = left;
                Func<Int32, Nullable<Boolean>> second = ParseNot();
                left = rowIndex =>
                {
                    Nullable<Boolean> firstValue = first(rowIndex);
                    if (firstValue != true) { return firstValue; }
                    return second(rowIndex);
                };
            }
            return left;
        }

        // not-expression := NOT not-expression | ( or-expression ) | comparison
        private Func<Int32, Nullable<Boolean>> ParseNot()
        {
            if (IsKeyword("NOT"))
            {
                this.position = this.position + 1;
                Func<Int32, Nullable<Boolean>> inner = ParseNot();
                return rowIndex =>
                {
                    Nullable<Boolean> value = inner(rowIndex);
                    if (value == null) { return null; }
                    return value.Value == false;
                };
            }
            if (IsKind(TokenKind.LeftParenthesis))
            {
                this.position = this.position + 1;
                Func<Int32, Nullable<Boolean>> inner = ParseOr();
                if (IsKind(TokenKind.RightParenthesis) == false) { throw SyntaxError("missing ')'"); }
                this.position = this.position + 1;
                return inner;
            }
            return ParseComparison();
        }

        // comparison := column operator literal | column IS [NOT] NULL
        private Func<Int32, Nullable<Boolean>> ParseComparison()
        {
            if (this.position >= this.tokens.Count) { throw SyntaxError("a column name is missing"); }
            Token nameToken = this.tokens[this.position];
            if (nameToken.Kind != TokenKind.Name || (nameToken.IsBracketed == false && IsReservedWord(nameToken.Text)))
            {
                if (nameToken.Kind == TokenKind.Name || nameToken.Kind == TokenKind.Operator) { throw SyntaxError($"a column name was expected before '{nameToken.Text}'"); }
                throw Unsupported($"'{nameToken.Text}' where a column name was expected");
            }
            this.position = this.position + 1;
            if (IsKind(TokenKind.LeftParenthesis)) { throw Unsupported($"the function {nameToken.Text}()"); }
            DataColumn column = this.table.Columns[nameToken.Text];
            if (column == null) { throw new EvaluateException($"Cannot find column [{nameToken.Text}]."); }

            if (IsKeyword("IS"))
            {
                this.position = this.position + 1;
                Boolean negated = false;
                if (IsKeyword("NOT"))
                {
                    negated = true;
                    this.position = this.position + 1;
                }
                if (IsKeyword("NULL") == false) { throw SyntaxError("IS must be followed by NULL or NOT NULL"); }
                this.position = this.position + 1;
                if (negated) { return rowIndex => column.IsNull(rowIndex) == false; }
                return rowIndex => column.IsNull(rowIndex);
            }
            if (IsKeyword("LIKE") || IsKeyword("IN") || IsKeyword("BETWEEN")) { throw Unsupported(this.tokens[this.position].Text.ToUpperInvariant()); }
            if (IsKind(TokenKind.Operator) == false)
            {
                if (this.position >= this.tokens.Count) { throw SyntaxError($"an operator is missing after '{nameToken.Text}'"); }
                throw Unsupported($"'{this.tokens[this.position].Text}' after the column '{nameToken.Text}'");
            }
            FilterComparisonOperator comparisonOperator = ToOperator(this.tokens[this.position].Text);
            this.position = this.position + 1;
            return ParseLiteralSide(column, comparisonOperator);
        }

        // The right-hand side of a comparison: a literal. NULL there makes the comparison unknown for every row, which is
        // what System.Data does with "X = NULL".
        private Func<Int32, Nullable<Boolean>> ParseLiteralSide(DataColumn column, FilterComparisonOperator comparisonOperator)
        {
            if (this.position >= this.tokens.Count) { throw SyntaxError($"a value is missing after '{Describe(comparisonOperator)}'"); }
            Token literalToken = this.tokens[this.position];
            this.position = this.position + 1;
            switch (literalToken.Kind)
            {
                case TokenKind.Text:
                    return column.CreateFilterComparison(comparisonOperator, literalToken.Text, this.table.Locale);
                case TokenKind.Number:
                    return column.CreateFilterComparison(comparisonOperator, ParseNumber(literalToken.Text), this.table.Locale);
                case TokenKind.Name:
                    if (literalToken.IsBracketed == false && String.Equals(literalToken.Text, "TRUE", StringComparison.OrdinalIgnoreCase)) { return column.CreateFilterComparison(comparisonOperator, true, this.table.Locale); }
                    if (literalToken.IsBracketed == false && String.Equals(literalToken.Text, "FALSE", StringComparison.OrdinalIgnoreCase)) { return column.CreateFilterComparison(comparisonOperator, false, this.table.Locale); }
                    if (literalToken.IsBracketed == false && String.Equals(literalToken.Text, "NULL", StringComparison.OrdinalIgnoreCase)) { return rowIndex => null; }
                    throw Unsupported($"comparing a column with another column ('{literalToken.Text}')");
                case TokenKind.Date:
                    throw Unsupported("#date# literals");
                default:
                    throw SyntaxError($"a value was expected after '{Describe(comparisonOperator)}'");
            }
        }

        private Decimal ParseNumber(String text)
        {
            Decimal number;
            if (Decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) { return number; }
            throw SyntaxError($"'{text}' is not a number this filter can read");
        }

        private static FilterComparisonOperator ToOperator(String text)
        {
            switch (text)
            {
                case "=": return FilterComparisonOperator.Equal;
                case "<>": return FilterComparisonOperator.NotEqual;
                case "<": return FilterComparisonOperator.LessThan;
                case "<=": return FilterComparisonOperator.LessThanOrEqual;
                case ">": return FilterComparisonOperator.GreaterThan;
                default: return FilterComparisonOperator.GreaterThanOrEqual;
            }
        }

        private Boolean IsKeyword(String keyword)
        {
            if (this.position >= this.tokens.Count) { return false; }
            Token token = this.tokens[this.position];
            return token.Kind == TokenKind.Name && token.IsBracketed == false && String.Equals(token.Text, keyword, StringComparison.OrdinalIgnoreCase);
        }

        private Boolean IsKind(TokenKind kind)
        {
            return this.position < this.tokens.Count && this.tokens[this.position].Kind == kind;
        }

        private static Boolean IsReservedWord(String word)
        {
            switch (word.ToUpperInvariant())
            {
                case "AND":
                case "OR":
                case "NOT":
                case "IS":
                case "NULL":
                case "TRUE":
                case "FALSE":
                case "LIKE":
                case "IN":
                    return true;
                default:
                    return false;
            }
        }

        private SyntaxErrorException SyntaxError(String problem)
        {
            return new SyntaxErrorException($"Syntax error in the filter \"{this.expression}\": {problem}.");
        }

        private NotImplementedException Unsupported(String what)
        {
            return new NotImplementedException($"The filter \"{this.expression}\" uses {what}, which DataTable.Select does not support. {SUPPORTED_FORMS} Filter the rows with LINQ instead.");
        }
        #endregion

        #region Private Methods - Tokenizing
        // Splits the expression into names, 'text', numbers, #dates#, operators and parentheses.
        private List<Token> Tokenize(String text)
        {
            List<Token> result = new List<Token>();
            Int32 index = 0;
            while (index < text.Length)
            {
                Char current = text[index];
                if (Char.IsWhiteSpace(current))
                {
                    index = index + 1;
                    continue;
                }
                if (current == '(' || current == ')')
                {
                    result.Add(new Token(current == '(' ? TokenKind.LeftParenthesis : TokenKind.RightParenthesis, current.ToString(), false));
                    index = index + 1;
                    continue;
                }
                if (current == '\'')
                {
                    index = ReadQuoted(text, index, result);
                    continue;
                }
                if (current == '[')
                {
                    index = ReadBracketedName(text, index, result);
                    continue;
                }
                if (current == '#')
                {
                    Int32 close = text.IndexOf('#', index + 1);
                    if (close < 0) { throw SyntaxError("a #date# literal is not closed"); }
                    result.Add(new Token(TokenKind.Date, text.Substring(index, close - index + 1), false));
                    index = close + 1;
                    continue;
                }
                if (current == '=' || current == '<' || current == '>')
                {
                    index = ReadOperator(text, index, result);
                    continue;
                }
                if (Char.IsDigit(current) || (current == '.' && index + 1 < text.Length && Char.IsDigit(text[index + 1])) || (current == '-' && StartsNegativeNumber(text, index, result)))
                {
                    index = ReadNumber(text, index, result);
                    continue;
                }
                if (Char.IsLetter(current) || current == '_')
                {
                    Int32 end = index;
                    while (end < text.Length && (Char.IsLetterOrDigit(text[end]) || text[end] == '_')) { end = end + 1; }
                    result.Add(new Token(TokenKind.Name, text.Substring(index, end - index), false));
                    index = end;
                    continue;
                }
                if (current == '!' && index + 1 < text.Length && text[index + 1] == '=') { throw Unsupported("'!=' (write '<>')"); }
                throw Unsupported($"'{current}'");
            }
            return result;
        }

        // 'text', where a quote inside is written twice.
        private Int32 ReadQuoted(String text, Int32 start, List<Token> result)
        {
            StringBuilder value = new StringBuilder();
            Int32 index = start + 1;
            while (true)
            {
                if (index >= text.Length) { throw SyntaxError("a 'text' value is not closed"); }
                if (text[index] == '\'')
                {
                    if (index + 1 < text.Length && text[index + 1] == '\'')
                    {
                        value.Append('\'');
                        index = index + 2;
                        continue;
                    }
                    result.Add(new Token(TokenKind.Text, value.ToString(), false));
                    return index + 1;
                }
                value.Append(text[index]);
                index = index + 1;
            }
        }

        // [column name], where a backslash escapes the next character, as in System.Data.
        private Int32 ReadBracketedName(String text, Int32 start, List<Token> result)
        {
            StringBuilder name = new StringBuilder();
            Int32 index = start + 1;
            while (true)
            {
                if (index >= text.Length) { throw SyntaxError("a [column name] is not closed"); }
                Char current = text[index];
                if (current == '\\' && index + 1 < text.Length)
                {
                    name.Append(text[index + 1]);
                    index = index + 2;
                    continue;
                }
                if (current == ']')
                {
                    result.Add(new Token(TokenKind.Name, name.ToString(), true));
                    return index + 1;
                }
                name.Append(current);
                index = index + 1;
            }
        }

        private static Int32 ReadOperator(String text, Int32 start, List<Token> result)
        {
            Char first = text[start];
            Char next = start + 1 < text.Length ? text[start + 1] : '\0';
            String symbol = first.ToString();
            if (first == '<' && (next == '>' || next == '=')) { symbol = text.Substring(start, 2); }
            if (first == '>' && next == '=') { symbol = ">="; }
            result.Add(new Token(TokenKind.Operator, symbol, false));
            return start + symbol.Length;
        }

        private static Int32 ReadNumber(String text, Int32 start, List<Token> result)
        {
            Int32 index = start;
            if (text[index] == '-') { index = index + 1; }
            while (index < text.Length && (Char.IsDigit(text[index]) || text[index] == '.')) { index = index + 1; }
            if (index < text.Length && (text[index] == 'e' || text[index] == 'E'))
            {
                index = index + 1;
                if (index < text.Length && (text[index] == '+' || text[index] == '-')) { index = index + 1; }
                while (index < text.Length && Char.IsDigit(text[index])) { index = index + 1; }
            }
            result.Add(new Token(TokenKind.Number, text.Substring(start, index - start), false));
            return index;
        }

        // A minus sign starts a number only where a value is expected: right after an operator.
        private static Boolean StartsNegativeNumber(String text, Int32 index, List<Token> result)
        {
            if (index + 1 >= text.Length) { return false; }
            Char next = text[index + 1];
            if (Char.IsDigit(next) == false && next != '.') { return false; }
            return result.Count > 0 && result[result.Count - 1].Kind == TokenKind.Operator;
        }
        #endregion

        #region Private Methods - Sorting
        // sort := column [ASC | DESC] { , column [ASC | DESC] }. Ties keep row order.
        private static Comparison<DataRow> ParseSort(DataTable table, String sort)
        {
            List<Comparison<Int32>> keys = new List<Comparison<Int32>>();
            foreach (String part in SplitSort(sort))
            {
                String trimmed = part.Trim();
                if (trimmed.Length == 0) { throw new SyntaxErrorException($"Syntax error in the sort \"{sort}\": an empty sort key."); }
                Boolean descending = false;
                String name = trimmed;
                if (EndsWithWord(trimmed, "DESC"))
                {
                    descending = true;
                    name = trimmed.Substring(0, trimmed.Length - 4).TrimEnd();
                }
                else if (EndsWithWord(trimmed, "ASC"))
                {
                    name = trimmed.Substring(0, trimmed.Length - 3).TrimEnd();
                }
                if (name.Length > 1 && name[0] == '[' && name[name.Length - 1] == ']') { name = name.Substring(1, name.Length - 2); }
                DataColumn column = table.Columns[name];
                if (column == null) { throw new IndexOutOfRangeException($"Cannot find column {name}."); }
                Comparison<Int32> compareRows = column.CreateRowComparison(table.Locale);
                if (descending)
                {
                    Comparison<Int32> ascending = compareRows;
                    compareRows = (left, right) => ascending(right, left);
                }
                keys.Add(compareRows);
            }
            Comparison<Int32>[] orderedKeys = keys.ToArray();
            return (left, right) =>
            {
                for (Int32 key = 0; key < orderedKeys.Length; key++)
                {
                    Int32 comparison = orderedKeys[key](left.RowIndex, right.RowIndex);
                    if (comparison != 0) { return comparison; }
                }
                return left.RowIndex.CompareTo(right.RowIndex);
            };
        }

        // Splits on commas that are not inside [brackets].
        private static List<String> SplitSort(String sort)
        {
            List<String> parts = new List<String>();
            Int32 start = 0;
            Boolean inBrackets = false;
            for (Int32 index = 0; index < sort.Length; index++)
            {
                if (sort[index] == '[') { inBrackets = true; }
                else if (sort[index] == ']') { inBrackets = false; }
                else if (sort[index] == ',' && inBrackets == false)
                {
                    parts.Add(sort.Substring(start, index - start));
                    start = index + 1;
                }
            }
            parts.Add(sort.Substring(start));
            return parts;
        }

        private static Boolean EndsWithWord(String text, String word)
        {
            if (text.Length <= word.Length) { return false; }
            if (text.EndsWith(word, StringComparison.OrdinalIgnoreCase) == false) { return false; }
            Char before = text[text.Length - word.Length - 1];
            return Char.IsWhiteSpace(before) || before == ']';
        }
        #endregion

        #region Nested Types
        private enum TokenKind
        {
            Name,
            Text,
            Number,
            Date,
            Operator,
            LeftParenthesis,
            RightParenthesis
        }

        private readonly struct Token
        {
            internal Token(TokenKind kind, String text, Boolean isBracketed)
            {
                this.Kind = kind;
                this.Text = text;
                this.IsBracketed = isBracketed;
            }

            internal TokenKind Kind { get; }

            internal String Text { get; }

            // A [bracketed] name is always a column, even when it spells a keyword.
            internal Boolean IsBracketed { get; }
        }
        #endregion
    }
}
