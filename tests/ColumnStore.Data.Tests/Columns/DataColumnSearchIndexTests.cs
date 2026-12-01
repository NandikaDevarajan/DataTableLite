///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The searchable column. The index must give the same answer a full scan would give, after any sequence of
//   appends, writes, nulls, deletes, detached rows and clears - while being maintained on write rather than rebuilt.
// Design Considerations: Every test compares against what the table holds, row by row, so a stale bucket shows up as
//   a wrong answer and not only as a wrong count. The custom key test pins the reason the selector and comparer exist:
//   callers that need case-insensitive or normalised matching get it without the library knowing their rules.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;

using Xunit;

namespace ColumnStore.Data.Tests.Columns
{
    /// <summary>
    /// Tests for <see cref="DataColumnSearchIndex{T, TKey}"/> and <see cref="DataColumn{T}.CreateSearchIndex{TKey}"/>.
    /// </summary>
    public sealed class DataColumnSearchIndexTests
    {
        #region Public Methods
        /// <summary>
        /// Rows that were in the table before the index was created are found, in row order.
        /// </summary>
        [Fact]
        public void FindsRowsThatExistedBeforeTheIndex()
        {
            DataTable table = BuildTable("a", "b", "a", "c");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(StringComparer.Ordinal);

            Assert.Equal(new[] { 0, 2 }, index.FindRowIndexes("a"));
            Assert.Equal(new[] { 1 }, index.FindRowIndexes("b"));
            Assert.Empty(index.FindRowIndexes("z"));
            Assert.Empty(index.FindRowIndexes(null));
        }

        /// <summary>
        /// Writes after the first search move rows between keys without a rebuild.
        /// </summary>
        [Fact]
        public void WritesMoveRowsBetweenKeys()
        {
            DataTable table = BuildTable("a", "b", "a");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(StringComparer.Ordinal);
            Assert.Equal(new[] { 0, 2 }, index.FindRowIndexes("a"));

            table.Rows[0].Set<String>("Name", "b");
            Assert.Equal(new[] { 2 }, index.FindRowIndexes("a"));
            Assert.Equal(new[] { 0, 1 }, index.FindRowIndexes("b"));

            table.Rows[2].SetNull("Name");
            Assert.Empty(index.FindRowIndexes("a"));
            Assert.Equal(new[] { 2 }, index.FindNullRowIndexes());

            Name(table).SetValue(2, "a");
            Assert.Equal(new[] { 2 }, index.FindRowIndexes("a"));
            Assert.Empty(index.FindNullRowIndexes());
        }

        /// <summary>
        /// Rows appended after the index was searched are found, whether written by Set, Add(values) or AddAtEnd.
        /// </summary>
        [Fact]
        public void FindsRowsAppendedAfterTheLastSearch()
        {
            DataTable table = BuildTable("a");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(StringComparer.Ordinal);
            Assert.Equal(new[] { 0 }, index.FindRowIndexes("a"));

            table.Rows.AddNewRow().Set<String>("Name", "a");
            table.Rows.Add(2, "a");
            DataRow detached = table.Rows.NewRow();
            detached.Set<String>("Name", "a");
            table.Rows.AddAtEnd(detached);

            Assert.Equal(new[] { 0, 1, 2, 4 }, index.FindRowIndexes("a"));
        }

        /// <summary>
        /// Deleted rows and rows that are not part of the table yet are left out; an added detached row is found.
        /// </summary>
        [Fact]
        public void LeavesOutDeletedAndDetachedRows()
        {
            DataTable table = BuildTable("a", "a", "a");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(StringComparer.Ordinal);

            table.Rows.RemoveAt(1);
            Assert.Equal(new[] { 0, 2 }, index.FindRowIndexes("a"));

            DataRow detached = table.Rows.NewRow();
            detached.Set<String>("Name", "a");
            Assert.Equal(new[] { 0, 2 }, index.FindRowIndexes("a"));

            table.Rows.Add(detached);
            Assert.Equal(new[] { 0, 2, detached.RowIndex }, index.FindRowIndexes("a"));
        }

        /// <summary>
        /// Clearing the table empties the index; rows added afterwards are found.
        /// </summary>
        [Fact]
        public void ClearEmptiesTheIndex()
        {
            DataTable table = BuildTable("a", "b");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(StringComparer.Ordinal);
            Assert.Equal(new[] { 0 }, index.FindRowIndexes("a"));

            table.Clear();
            Assert.Empty(index.FindRowIndexes("a"));

            table.Rows.Add(1, "a");
            Assert.Equal(new[] { 0 }, index.FindRowIndexes("a"));
        }

        /// <summary>
        /// The key selector and comparer decide what matches: here, trimmed text compared case-insensitively.
        /// </summary>
        [Fact]
        public void KeySelectorAndComparerDecideWhatMatches()
        {
            DataTable table = BuildTable("Ann", " ann ", "ANN", "Bob");
            DataColumnSearchIndex<String, String> index = Name(table).CreateSearchIndex(value => value.Trim(), StringComparer.OrdinalIgnoreCase);

            Assert.Equal(new[] { 0, 1, 2 }, index.FindRowIndexes("aNn"));

            table.Rows[3].Set<String>("Name", "  ANN");
            Assert.Equal(new[] { 0, 1, 2, 3 }, index.FindRowIndexes("ann"));
        }

        /// <summary>
        /// A value-type column is searchable by value; FindRows returns the rows themselves.
        /// </summary>
        [Fact]
        public void IndexesValueTypeColumns()
        {
            DataTable table = BuildTable("a", "b", "c");
            DataColumn<Int32> id = (DataColumn<Int32>)table.Columns["Id"];
            DataColumnSearchIndex<Int32, Int32> index = id.CreateSearchIndex(EqualityComparer<Int32>.Default);

            table.Rows[2].Set<Int32>("Id", 0);
            IReadOnlyList<DataRow> rows = index.FindRows(0);
            Assert.Equal(2, rows.Count);
            Assert.Equal("a", rows[0].Get<String>("Name"));
            Assert.Equal("c", rows[1].Get<String>("Name"));
        }

        /// <summary>
        /// Dropping the index stops its maintenance; a new index starts from the table as it is.
        /// </summary>
        [Fact]
        public void DropAndRecreate()
        {
            DataTable table = BuildTable("a", "b");
            DataColumn<String> name = Name(table);
            DataColumnSearchIndex<String, String> first = name.CreateSearchIndex(StringComparer.Ordinal);
            Assert.True(name.HasSearchIndex);

            name.DropSearchIndex();
            Assert.False(name.HasSearchIndex);
            table.Rows[1].Set<String>("Name", "a");

            DataColumnSearchIndex<String, String> second = name.CreateSearchIndex(StringComparer.Ordinal);
            Assert.Equal(new[] { 0, 1 }, second.FindRowIndexes("a"));
        }

        /// <summary>
        /// Random writes, nulls, appends and deletes: the index always agrees with a full scan.
        /// </summary>
        [Fact]
        public void AgreesWithAFullScanAfterRandomChanges()
        {
            DataTable table = BuildTable("a", "b", "c", "a", "b");
            DataColumn<String> name = Name(table);
            DataColumnSearchIndex<String, String> index = name.CreateSearchIndex(StringComparer.Ordinal);
            String[] keys = { "a", "b", "c", "d" };
            Random random = new Random(20261127);
            for (Int32 step = 0; step < 2000; step++)
            {
                ApplyRandomChange(table, keys, random);
                if (step % 7 == 0) { AssertAgreesWithScan(table, index, keys); }
            }
            AssertAgreesWithScan(table, index, keys);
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

        private static void ApplyRandomChange(DataTable table, String[] keys, Random random)
        {
            Int32 action = random.Next(5);
            if (action == 0 || table.Rows.Count == 0)
            {
                table.Rows.Add(table.Rows.Count, keys[random.Next(keys.Length)]);
                return;
            }
            DataRow row = table.Rows[random.Next(table.Rows.Count)];
            if (action == 1) { row.SetNull("Name"); return; }
            if (action == 2) { table.Rows.Remove(row); return; }
            row.Set<String>("Name", keys[random.Next(keys.Length)]);
        }

        private static void AssertAgreesWithScan(DataTable table, DataColumnSearchIndex<String, String> index, String[] keys)
        {
            DataColumn<String> name = Name(table);
            foreach (String key in keys)
            {
                List<Int32> expected = new List<Int32>();
                foreach (DataRow row in table.Rows)
                {
                    if (name.IsNull(row.RowIndex) == false && name.Get(row.RowIndex) == key) { expected.Add(row.RowIndex); }
                }
                Assert.Equal(expected, index.FindRowIndexes(key));
            }
        }
        #endregion
    }
}
