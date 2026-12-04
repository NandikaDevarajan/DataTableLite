///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: DataTable.Select(filter, sort) and ToTable(distinct, columns) give the same answers as System.Data.
// Design Considerations: Every filter and sort runs on two tables holding the same rows - a System.Data.DataTable and
//   a ColumnStore.Data.DataTable - and the selected rows are compared by key, in order. So "same answers as
//   System.Data" is measured here, not claimed. The rows are chosen to hit the places where a naive filter differs:
//   case, trailing spaces, a quote in the text, empty text against null, null cells under NOT, numbers that do not fit
//   the column's type, and a deleted row that must never be selected.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;
using System.Data;

using Xunit;

namespace ColumnStore.Data.Tests.Compatibility
{
    /// <summary>
    /// Tests for <see cref="DataTable.Select(String, String)"/> and <see cref="DataTable.ToTable(Boolean, String[])"/>,
    /// each checked against <see cref="System.Data.DataTable"/>.
    /// </summary>
    public sealed class SelectFilterCompatibilityTests
    {
        #region Private Constants
        // Key, Name, Code, Amount, Active. Key 8 is deleted after loading.
        private static readonly Object[][] ROWS = new Object[][]
        {
            new Object[] { 1, "Alpha", 10, 1.5m, true },
            new Object[] { 2, "alpha ", 20, 2.5m, false },
            new Object[] { 3, "O'Brien", null, 3.0m, null },
            new Object[] { 4, null, 30, null, true },
            new Object[] { 5, "Beta", 10, 10m, false },
            new Object[] { 6, "", 40, 0m, true },
            new Object[] { 7, "beta", null, -1.25m, null },
            new Object[] { 8, "Gamma", 50, 100m, true },
            new Object[] { 9, "Delta", 10, 1.5m, true },
            new Object[] { 10, "Beta", 10, 10m, false },
        };
        private const Int32 DELETED_KEY = 8;
        #endregion

        #region Public Methods
        /// <summary>
        /// Each filter selects the same rows as System.Data. (The order is compared separately, below.)
        /// </summary>
        /// <param name="filter">The filter.</param>
        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("Name = 'alpha'")]
        [InlineData("Name = 'ALPHA   '")]
        [InlineData("Name <> 'alpha'")]
        [InlineData("Name = 'O''Brien'")]
        [InlineData("Name = ''")]
        [InlineData("Name IS NULL")]
        [InlineData("Name IS NOT NULL")]
        [InlineData("Name = '' OR Name IS NULL")]
        [InlineData("(Name = '' OR Name IS NULL)")]
        [InlineData("Name > 'b'")]
        [InlineData("Name <= 'B'")]
        [InlineData("[Name] = 'Beta'")]
        [InlineData("name = 'beta'")]
        [InlineData("Code = 10")]
        [InlineData("Code = '10'")]
        [InlineData("Code > 15")]
        [InlineData("Code >= 20 AND Code <= 40")]
        [InlineData("Code <> 10")]
        [InlineData("NOT (Code = 10)")]
        [InlineData("NOT Code = 10")]
        [InlineData("Code = 10.5")]
        [InlineData("Code < 10.5")]
        [InlineData("Code = 9999999999")]
        [InlineData("Code < 9999999999")]
        [InlineData("Code = NULL")]
        [InlineData("Name = NULL")]
        [InlineData("Amount = 2.5")]
        [InlineData("Amount = 3")]
        [InlineData("Amount < 0")]
        [InlineData("Amount = -1.25")]
        [InlineData("Amount >= -1.25 AND Amount < 2")]
        [InlineData("Active = TRUE")]
        [InlineData("Active = false")]
        [InlineData("Active <> true")]
        [InlineData("Active = 'true'")]
        [InlineData("NOT (Active = true)")]
        [InlineData("Code = 10 AND Name = 'Beta'")]
        [InlineData("Code = 10 OR Amount IS NULL")]
        [InlineData("Name = 'x' OR Code IS NULL")]
        [InlineData("Code < 30 AND NOT (Name IS NULL)")]
        [InlineData("Code = 10 AND (Name = 'Beta' OR Amount = 1.5) AND Active IS NOT NULL")]
        [InlineData("NOT (Code = 10 OR Name = 'alpha')")]
        [InlineData("NOT (Code = 20 AND Name = 'alpha')")]
        [InlineData("NOT (Code > 0 AND Amount > 0)")]
        [InlineData("NOT (Code IS NULL OR Amount > 0)")]
        [InlineData("NOT (Code = 99 OR Amount = 99)")]
        [InlineData("NOT (NOT (Code = 10))")]
        [InlineData("NOT (Code = 10) OR Name = 'Beta'")]
        [InlineData("NOT (Code = 10) AND Name IS NOT NULL")]
        [InlineData("(Code = 99 OR Amount = 99) OR Active = false")]
        [InlineData("Key = 8")]
        [InlineData("Key >= 1")]
        [InlineData(" Key = 5 ")]
        public void FilterSelectsTheSameRowsAsSystemData(String filter)
        {
            Assert.Equal(SortedKeysOf(BuildFrameworkTable().Select(filter)), SortedKeysOf(BuildLiteTable().Select(filter)));
        }

        /// <summary>
        /// Without a sort, the rows come in row order. For a filter of equalities - the form callers use with
        /// FirstOrDefault - that is also the order System.Data returns.
        /// </summary>
        /// <param name="filter">The filter.</param>
        [Theory]
        [InlineData("Code = 10")]
        [InlineData("Name = 'beta'")]
        [InlineData("Code = 10 AND Active = false")]
        [InlineData(" Name = 'Beta' AND Code = 10 ")]
        [InlineData("Amount = 1.5")]
        public void EqualityFilterReturnsRowsInTheSameOrderAsSystemData(String filter)
        {
            Assert.Equal(KeysOf(BuildFrameworkTable().Select(filter)), KeysOf(BuildLiteTable().Select(filter)));
        }

        /// <summary>
        /// Without a sort, rows always come in row order - also where System.Data would return them in the order of an
        /// index it built for the filter.
        /// </summary>
        [Fact]
        public void UnsortedRowsComeInRowOrder()
        {
            Assert.Equal("1,2,3,5,6,7,9,10", KeysOf(BuildLiteTable().Select("Name IS NOT NULL")));
            Assert.Equal("3,5,7,9,10", KeysOf(BuildLiteTable().Select("Name > 'b'")));
        }

        /// <summary>
        /// Each sort, with and without a filter, orders the rows as System.Data does.
        /// </summary>
        /// <param name="filter">The filter.</param>
        /// <param name="sort">The sort.</param>
        [Theory]
        [InlineData("", "Name ASC")]
        [InlineData("", "Name DESC")]
        [InlineData("", "Name")]
        [InlineData("", "Code DESC, Name")]
        [InlineData("", "Amount")]
        [InlineData("", "Active DESC, Key DESC")]
        [InlineData("", "[Code] asc, [Amount] desc")]
        [InlineData("Code = 10", "Name DESC")]
        [InlineData("Code IS NOT NULL", "Amount, Name")]
        [InlineData("Code = 10", "")]
        public void SortOrdersTheRowsAsSystemDataDoes(String filter, String sort)
        {
            Assert.Equal(KeysOf(BuildFrameworkTable().Select(filter, sort)), KeysOf(BuildLiteTable().Select(filter, sort)));
        }

        /// <summary>
        /// A column that does not exist is reported with the same exception type as System.Data.
        /// </summary>
        [Fact]
        public void UnknownColumnThrowsEvaluateException()
        {
            Assert.Throws<EvaluateException>(() => BuildFrameworkTable().Select("Missing = 1"));
            EvaluateException failure = Assert.Throws<EvaluateException>(() => BuildLiteTable().Select("Missing = 1"));
            Assert.Contains("Missing", failure.Message);
        }

        /// <summary>
        /// Malformed filters are reported with the same exception type as System.Data.
        /// </summary>
        /// <param name="filter">The filter.</param>
        [Theory]
        [InlineData("Name = 'unclosed")]
        [InlineData("(Code = 10")]
        [InlineData("Code = 10)")]
        [InlineData("Code = 10 AND")]
        [InlineData("Code =")]
        public void MalformedFilterThrowsSyntaxErrorException(String filter)
        {
            Assert.ThrowsAny<SyntaxErrorException>(() => BuildFrameworkTable().Select(filter));
            Assert.ThrowsAny<SyntaxErrorException>(() => BuildLiteTable().Select(filter));
        }

        /// <summary>
        /// A value that cannot be converted to the column's type fails as in System.Data, not by matching nothing.
        /// </summary>
        [Fact]
        public void UnconvertibleValueThrowsEvaluateException()
        {
            Assert.ThrowsAny<Exception>(() => BuildFrameworkTable().Select("Code = 'abc'"));
            EvaluateException failure = Assert.Throws<EvaluateException>(() => BuildLiteTable().Select("Code = 'abc'"));
            Assert.Contains("Code", failure.Message);
        }

        /// <summary>
        /// Forms outside the supported grammar throw NotImplementedException naming what is supported, instead of
        /// matching the wrong rows.
        /// </summary>
        /// <param name="filter">The filter.</param>
        [Theory]
        [InlineData("Name LIKE 'a%'")]
        [InlineData("Code IN (10, 20)")]
        [InlineData("Len(Name) = 4")]
        [InlineData("Code = Key")]
        [InlineData("Code + 1 = 11")]
        [InlineData("Code != 10")]
        [InlineData("Key = #2026-01-01#")]
        public void UnsupportedFormsThrowNotImplemented(String filter)
        {
            NotImplementedException failure = Assert.Throws<NotImplementedException>(() => BuildLiteTable().Select(filter));
            Assert.Contains("Supported:", failure.Message);
        }

        /// <summary>
        /// A sort on a column that does not exist fails as System.Data's does.
        /// </summary>
        [Fact]
        public void SortOnUnknownColumnThrows()
        {
            Assert.Throws<IndexOutOfRangeException>(() => BuildFrameworkTable().Select(String.Empty, "Missing"));
            Assert.Throws<IndexOutOfRangeException>(() => BuildLiteTable().Select(String.Empty, "Missing"));
        }

        /// <summary>
        /// ToTable(distinct) keeps the first of each set of equal rows, exactly as DefaultView.ToTable(distinct) does,
        /// for every column and for a chosen set of columns.
        /// </summary>
        /// <param name="distinct">Whether to drop duplicates.</param>
        /// <param name="columns">Comma-separated column names; empty for every column.</param>
        [Theory]
        [InlineData(true, "")]
        [InlineData(false, "")]
        [InlineData(true, "Code")]
        [InlineData(true, "Name,Code")]
        [InlineData(true, "Active,Code")]
        [InlineData(false, "Amount,Key")]
        public void ToTableMatchesDefaultViewToTable(Boolean distinct, String columns)
        {
            String[] columnNames = columns.Length == 0 ? new String[0] : columns.Split(',');
            System.Data.DataTable expected = BuildFrameworkTable().DefaultView.ToTable(distinct, columnNames);
            DataTable actual = BuildLiteTable().ToTable(distinct, columnNames);
            Assert.Equal(expected.Columns.Count, actual.Columns.Count);
            for (Int32 ordinal = 0; ordinal < expected.Columns.Count; ordinal++)
            {
                Assert.Equal(expected.Columns[ordinal].ColumnName, actual.Columns[ordinal].ColumnName);
                Assert.Equal(expected.Columns[ordinal].DataType, actual.Columns[ordinal].DataType);
            }
            Assert.Equal(expected.Rows.Count, actual.Rows.Count);
            for (Int32 rowIndex = 0; rowIndex < expected.Rows.Count; rowIndex++)
            {
                for (Int32 ordinal = 0; ordinal < expected.Columns.Count; ordinal++)
                {
                    Assert.Equal(expected.Rows[rowIndex][ordinal], actual.Rows[rowIndex][ordinal]);
                }
            }
            Assert.Equal("Items", actual.TableName);
        }

        /// <summary>
        /// ToTable refuses a column that is not in the table, or one named twice.
        /// </summary>
        [Fact]
        public void ToTableRejectsUnknownAndRepeatedColumns()
        {
            DataTable table = BuildLiteTable();
            Assert.Throws<ArgumentException>(() => table.ToTable(true, "Missing"));
            Assert.Throws<ArgumentException>(() => table.ToTable(true, "Code", "code"));
        }
        #endregion

        #region Private Methods
        private static System.Data.DataTable BuildFrameworkTable()
        {
            System.Data.DataTable table = new System.Data.DataTable("Items");
            table.Columns.Add("Key", typeof(Int32));
            table.Columns.Add("Name", typeof(String));
            table.Columns.Add("Code", typeof(Int32));
            table.Columns.Add("Amount", typeof(Decimal));
            table.Columns.Add("Active", typeof(Boolean));
            foreach (Object[] values in ROWS) { table.Rows.Add(ToFrameworkValues(values)); }
            table.AcceptChanges();
            foreach (System.Data.DataRow row in table.Select("Key = " + DELETED_KEY)) { row.Delete(); }
            return table;
        }

        private static DataTable BuildLiteTable()
        {
            DataTable table = new DataTable("Items");
            table.Columns.Add<Int32>("Key", false);
            table.Columns.Add<String>("Name", true);
            table.Columns.Add<Int32>("Code", true);
            table.Columns.Add<Decimal>("Amount", true);
            table.Columns.Add<Boolean>("Active", true);
            foreach (Object[] values in ROWS) { table.Rows.Add(values); }
            foreach (DataRow row in table.Select())
            {
                if (row.Get<Int32>("Key") == DELETED_KEY) { row.Delete(); }
            }
            return table;
        }

        private static Object[] ToFrameworkValues(Object[] values)
        {
            Object[] converted = new Object[values.Length];
            for (Int32 index = 0; index < values.Length; index++) { converted[index] = values[index] ?? DBNull.Value; }
            return converted;
        }

        private static String KeysOf(System.Data.DataRow[] rows)
        {
            List<Int32> keys = new List<Int32>();
            foreach (System.Data.DataRow row in rows) { keys.Add((Int32)row["Key"]); }
            return String.Join(",", keys);
        }

        private static String SortedKeysOf(System.Data.DataRow[] rows)
        {
            List<Int32> keys = new List<Int32>();
            foreach (System.Data.DataRow row in rows) { keys.Add((Int32)row["Key"]); }
            keys.Sort();
            return String.Join(",", keys);
        }

        private static String SortedKeysOf(DataRow[] rows)
        {
            List<Int32> keys = new List<Int32>();
            foreach (DataRow row in rows) { keys.Add(row.Get<Int32>("Key")); }
            keys.Sort();
            return String.Join(",", keys);
        }

        private static String KeysOf(DataRow[] rows)
        {
            List<Int32> keys = new List<Int32>();
            foreach (DataRow row in rows) { keys.Add(row.Get<Int32>("Key")); }
            return String.Join(",", keys);
        }
        #endregion
    }
}
