///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The searchable column. Its index must give the same answer a full scan would give, after any sequence of
//   appends, writes, nulls, deletes, detached rows and clears - while being maintained on every write, never rebuilt.
// Design Considerations: Every check compares against what the table holds, row by row, so a stale entry shows up as a
//   wrong answer and not only as a wrong count. The comparer test pins why a comparer can be passed: callers that need
//   case-insensitive matching get it without the library knowing their rules.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;

using Xunit;

namespace ColumnStore.Data.Tests.Columns
{
    /// <summary>
    /// Tests for <see cref="DataColumn{T}.MakeSearchable(IEqualityComparer{T})"/> and the column search methods.
    /// </summary>
    public sealed class SearchableColumnTests
    {
        #region Public Methods
        /// <summary>
        /// A column is not searchable until asked; searching it before then fails clearly.
        /// </summary>
        [Fact]
        public void NotSearchableByDefault()
        {
            DataTable table = BuildTable("a");
            Assert.False(Name(table).IsSearchable);
            InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => Name(table).FindRowIndexes("a"));
            Assert.Contains("Name", failure.Message);
        }

        /// <summary>
        /// Rows that were in the table before the column was made searchable are found, in row order.
        /// </summary>
        [Fact]
        public void FindsRowsThatExistedBeforeMakeSearchable()
        {
            DataTable table = BuildTable("a", "b", "a", "c");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            Assert.True(name.IsSearchable);
            Assert.Equal(new[] { 0, 2 }, name.FindRowIndexes("a"));
            Assert.Equal(new[] { 1 }, name.FindRowIndexes("b"));
            Assert.Empty(name.FindRowIndexes("z"));
            Assert.Empty(name.FindRowIndexes((String)null));
        }

        /// <summary>
        /// Every write moves the row from its old value to its new value.
        /// </summary>
        [Fact]
        public void WritesMoveRowsBetweenValues()
        {
            DataTable table = BuildTable("a", "b", "a");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            table.Rows[0].Set<String>("Name", "b");
            Assert.Equal(new[] { 2 }, name.FindRowIndexes("a"));
            Assert.Equal(new[] { 0, 1 }, name.FindRowIndexes("b"));

            table.Rows[2].SetNull("Name");
            Assert.Empty(name.FindRowIndexes("a"));
            Assert.Equal(new[] { 2 }, name.FindNullRowIndexes());

            name.SetValue(2, "a");
            Assert.Equal(new[] { 2 }, name.FindRowIndexes("a"));
            Assert.Empty(name.FindNullRowIndexes());
        }

        /// <summary>
        /// Rows appended after the column was made searchable are found, whether written by Set, Add(values) or AddAtEnd.
        /// </summary>
        [Fact]
        public void FindsAppendedRows()
        {
            DataTable table = BuildTable("a");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            table.Rows.AddNewRow().Set<String>("Name", "a");
            table.Rows.Add(2, "a");
            DataRow detached = table.Rows.NewRow();
            detached.Set<String>("Name", "a");
            table.Rows.AddAtEnd(detached);

            Assert.Equal(new[] { 0, 1, 2, 4 }, name.FindRowIndexes("a"));
        }

        /// <summary>
        /// Deleted rows and rows that are not part of the table yet are left out; an added detached row is found.
        /// </summary>
        [Fact]
        public void LeavesOutDeletedAndDetachedRows()
        {
            DataTable table = BuildTable("a", "a", "a");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            table.Rows.RemoveAt(1);
            Assert.Equal(new[] { 0, 2 }, name.FindRowIndexes("a"));

            DataRow detached = table.Rows.NewRow();
            detached.Set<String>("Name", "a");
            Assert.Equal(new[] { 0, 2 }, name.FindRowIndexes("a"));

            table.Rows.Add(detached);
            Assert.Equal(new[] { 0, 2, detached.RowIndex }, name.FindRowIndexes("a"));
        }

        /// <summary>
        /// Clearing the table empties the index; rows added afterwards are found.
        /// </summary>
        [Fact]
        public void ClearEmptiesTheIndex()
        {
            DataTable table = BuildTable("a", "b");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            table.Clear();
            Assert.Empty(name.FindRowIndexes("a"));

            table.Rows.Add(1, "a");
            Assert.Equal(new[] { 0 }, name.FindRowIndexes("a"));
        }

        /// <summary>
        /// The comparer decides what matches: here, text compared case-insensitively.
        /// </summary>
        [Fact]
        public void ComparerDecidesWhatMatches()
        {
            DataTable table = BuildTable("Ann", "ann", "ANN", "Bob");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.OrdinalIgnoreCase);

            Assert.Equal(new[] { 0, 1, 2 }, name.FindRowIndexes("aNn"));

            table.Rows[3].Set<String>("Name", "aNN");
            Assert.Equal(new[] { 0, 1, 2, 3 }, name.FindRowIndexes("ann"));
        }

        /// <summary>
        /// A value-type column is searchable by value; FindRows returns the rows themselves.
        /// </summary>
        [Fact]
        public void SearchesValueTypeColumns()
        {
            DataTable table = BuildTable("a", "b", "c");
            DataColumn<Int32> id = (DataColumn<Int32>)table.Columns["Id"];
            id.MakeSearchable();

            table.Rows[2].Set<Int32>("Id", 0);
            IReadOnlyList<DataRow> rows = id.FindRows(0);
            Assert.Equal(2, rows.Count);
            Assert.Equal("a", rows[0].Get<String>("Name"));
            Assert.Equal("c", rows[1].Get<String>("Name"));
        }

        /// <summary>
        /// Searching through the untyped column: a value of another type is converted, DBNull finds null cells and a
        /// value that cannot be converted finds nothing.
        /// </summary>
        [Fact]
        public void SearchesThroughTheUntypedColumn()
        {
            DataTable table = BuildTable("a", "b", "c");
            DataColumn id = table.Columns["Id"];
            id.MakeSearchable();
            table.Columns["Name"].MakeSearchable();
            table.Rows[1].SetNull("Name");

            Assert.Equal(new[] { 1 }, id.FindRowIndexes((Object)1));
            Assert.Equal(new[] { 2 }, id.FindRowIndexes("2"));
            Assert.Empty(id.FindRowIndexes("not a number"));
            Assert.Equal(new[] { 1 }, table.Columns["Name"].FindRowIndexes(DBNull.Value));
            Assert.Equal("c", table.Columns["Name"].FindRows("c")[0].Get<String>("Name"));
        }

        /// <summary>
        /// Removing searchability stops maintenance; making the column searchable again starts from the table as it is.
        /// </summary>
        [Fact]
        public void RemoveAndMakeSearchableAgain()
        {
            DataTable table = BuildTable("a", "b");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);

            name.RemoveSearchable();
            Assert.False(name.IsSearchable);
            table.Rows[1].Set<String>("Name", "a");

            name.MakeSearchable(StringComparer.Ordinal);
            Assert.Equal(new[] { 0, 1 }, name.FindRowIndexes("a"));
        }

        /// <summary>
        /// Random writes, nulls, appends and deletes: the index always agrees with a full scan.
        /// </summary>
        [Fact]
        public void AgreesWithAFullScanAfterRandomChanges()
        {
            DataTable table = BuildTable("a", "b", "c", "a", "b");
            DataColumn<String> name = Name(table);
            name.MakeSearchable(StringComparer.Ordinal);
            String[] values = { "a", "b", "c", "d" };
            Random random = new Random(20261204);
            for (Int32 step = 0; step < 2000; step++)
            {
                ApplyRandomChange(table, values, random);
                if (step % 7 == 0) { AssertAgreesWithScan(table, values); }
            }
            AssertAgreesWithScan(table, values);
        }
        #endregion

        #region Private Methods
        private static DataTable BuildTable(params String[] names)
        {
            DataTable table = new DataTable("Search");
            table.Columns.Add("Id", typeof(Int32));
            table.Columns.Add("Name", typeof(String));
            for (Int32 position = 0; position < names.Length; position++)
            {
                table.Rows.Add(position, names[position]);
            }
            return table;
        }

        private static DataColumn<String> Name(DataTable table)
        {
            return (DataColumn<String>)table.Columns["Name"];
        }

        private static void ApplyRandomChange(DataTable table, String[] values, Random random)
        {
            Int32 action = random.Next(5);
            if (action == 0 || table.Rows.Count == 0)
            {
                table.Rows.Add(table.Rows.Count, values[random.Next(values.Length)]);
                return;
            }
            DataRow row = table.Rows[random.Next(table.Rows.Count)];
            if (action == 1) { row.SetNull("Name"); return; }
            if (action == 2) { table.Rows.Remove(row); return; }
            row.Set<String>("Name", values[random.Next(values.Length)]);
        }

        private static void AssertAgreesWithScan(DataTable table, String[] values)
        {
            DataColumn<String> name = Name(table);
            foreach (String value in values)
            {
                List<Int32> expected = new List<Int32>();
                foreach (DataRow row in table.Rows)
                {
                    if (name.IsNull(row.RowIndex) == false && name.Get(row.RowIndex) == value) { expected.Add(row.RowIndex); }
                }
                Assert.Equal(expected, name.FindRowIndexes(value));
            }
        }
        #endregion
    }
}
