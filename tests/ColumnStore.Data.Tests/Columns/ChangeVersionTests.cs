///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: Change versions. DataColumn.Version counts the writes to one column's cells; DataRowCollection.Version counts
//   row membership changes. A caller that caches something derived from a table (an index, a summary) reads the
//   versions when it builds the cache and compares them later: equal readings mean the cached data is still current.
// Design Considerations: The tests pin both directions - every write path moves the version, and reading, or writing
//   a different column, does not - because a version that misses a write makes a cache silently stale, and one that
//   moves on reads makes it useless.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;

using Xunit;

namespace ColumnStore.Data.Tests.Columns
{
    /// <summary>
    /// Tests for <see cref="DataColumn.Version"/> and <see cref="DataRowCollection.Version"/>.
    /// </summary>
    public sealed class ChangeVersionTests
    {
        #region Public Methods
        /// <summary>
        /// Every cell write path increases the written column's version and leaves the other columns' versions alone.
        /// </summary>
        [Fact]
        public void CellWritesIncreaseOnlyTheWrittenColumnsVersion()
        {
            DataTable table = BuildTable();
            DataRow row = table.Rows.AddNewRow();
            DataColumn id = table.Columns["Id"];
            DataColumn name = table.Columns["Name"];

            Int64 before = name.Version;
            Int64 idBefore = id.Version;
            row.Set<String>("Name", "first");
            Assert.True(name.Version > before, "Set<T> must move the version");
            Assert.Equal(idBefore, id.Version);

            before = name.Version;
            row.SetNull("Name");
            Assert.True(name.Version > before, "SetNull must move the version");

            before = name.Version;
            name.SetValue(row.RowIndex, "second");
            Assert.True(name.Version > before, "SetValue must move the version");

            before = name.Version;
            name.SetValue(row.RowIndex, DBNull.Value);
            Assert.True(name.Version > before, "SetValue(DBNull) must move the version");

            before = name.Version;
            name.Clear();
            Assert.True(name.Version > before, "Clear must move the version");
        }

        /// <summary>
        /// Reading cells does not move any version.
        /// </summary>
        [Fact]
        public void ReadsDoNotChangeVersions()
        {
            DataTable table = BuildTable();
            DataRow row = table.Rows.AddNewRow();
            row.Set<Int32>("Id", 7);
            row.Set<String>("Name", "seven");
            Int64 idVersion = table.Columns["Id"].Version;
            Int64 nameVersion = table.Columns["Name"].Version;
            Int64 rowsVersion = table.Rows.Version;

            Assert.Equal(7, row.Get<Int32>("Id"));
            Assert.Equal("seven", table.Columns["Name"].GetValue(row.RowIndex));
            Assert.False(table.Columns["Name"].IsNull(row.RowIndex));
            Assert.Equal(1, table.Rows.Count);

            Assert.Equal(idVersion, table.Columns["Id"].Version);
            Assert.Equal(nameVersion, table.Columns["Name"].Version);
            Assert.Equal(rowsVersion, table.Rows.Version);
        }

        /// <summary>
        /// Rows joining or leaving the table move the rows version; a row that is created but never added does not.
        /// </summary>
        [Fact]
        public void RowMembershipChangesIncreaseTheRowsVersion()
        {
            DataTable table = BuildTable();
            Int64 before = table.Rows.Version;
            DataRow first = table.Rows.AddNewRow();
            Assert.True(table.Rows.Version > before, "AddNewRow must move the rows version");

            before = table.Rows.Version;
            table.Rows.Add(2, "second");
            Assert.True(table.Rows.Version > before, "Add(values) must move the rows version");

            before = table.Rows.Version;
            DataRow detached = table.Rows.NewRow();
            Assert.Equal(before, table.Rows.Version);
            table.Rows.Add(detached);
            Assert.True(table.Rows.Version > before, "Add(row) must move the rows version");

            before = table.Rows.Version;
            DataRow discarded = table.Rows.NewRow();
            table.Rows.Discard(discarded);
            Assert.Equal(before, table.Rows.Version);

            before = table.Rows.Version;
            table.Rows.Remove(first);
            Assert.True(table.Rows.Version > before, "Remove must move the rows version");

            before = table.Rows.Version;
            table.Rows.RemoveAt(0);
            Assert.True(table.Rows.Version > before, "RemoveAt must move the rows version");

            before = table.Rows.Version;
            table.Clear();
            Assert.True(table.Rows.Version > before, "Clear must move the rows version");
        }
        #endregion

        #region Private Methods
        private static DataTable BuildTable()
        {
            DataTable table = new DataTable("Versions");
            table.Columns.Add("Id", typeof(Int32));
            table.Columns.Add("Name", typeof(String));
            return table;
        }
        #endregion
    }
}
