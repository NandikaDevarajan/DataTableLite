///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The column operations added for callers moving off System.Data: DataColumn.IsEmpty,
//   DataTable.CopyColumnTo and DataColumnCollection.ChangeDataType.
// Design Considerations: Each test checks what the table holds afterwards, row by row, including the cases that break a
//   naive version: deleted rows (never read, never block a change), detached rows, a failed conversion (the table must
//   be left exactly as it was), and typed handles taken before a type change.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;

using Xunit;

namespace ColumnStore.Data.Tests.Columns
{
    /// <summary>
    /// Tests for <see cref="DataColumn.IsEmpty"/>, <see cref="DataTable.CopyColumnTo(DataTable, String)"/> and
    /// <see cref="DataColumnCollection.ChangeDataType(String, Type, Func{Object, Object})"/>.
    /// </summary>
    public sealed class ColumnOperationsTests
    {
        #region Public Methods - IsEmpty
        /// <summary>
        /// A column with no rows, or with only null cells, is empty; one value anywhere makes it not empty.
        /// </summary>
        [Fact]
        public void IsEmptyIsTrueOnlyWhenEveryVisibleCellIsNull()
        {
            DataTable table = new DataTable("T");
            DataColumn<String> name = table.Columns.Add<String>("Name");
            Assert.True(name.IsEmpty());
            table.Rows.Add(new Object[] { null });
            table.Rows.Add(new Object[] { null });
            Assert.True(name.IsEmpty());
            table.Rows[1].Set<String>("Name", "x");
            Assert.False(name.IsEmpty());
            table.Rows[1].SetNull("Name");
            Assert.True(name.IsEmpty());
        }

        /// <summary>
        /// A value held only by a deleted row does not count.
        /// </summary>
        [Fact]
        public void IsEmptyIgnoresDeletedRows()
        {
            DataTable table = new DataTable("T");
            DataColumn<Int32> code = table.Columns.Add<Int32>("Code");
            table.Rows.Add(new Object[] { null });
            table.Rows.Add(new Object[] { 5 });
            Assert.False(code.IsEmpty());
            table.Rows[1].Delete();
            Assert.True(code.IsEmpty());
        }

        /// <summary>
        /// A column added to a table that already has rows starts empty; a non-null column with rows never is; a column
        /// removed from its table is.
        /// </summary>
        [Fact]
        public void IsEmptyForAddedNonNullAndRemovedColumns()
        {
            DataTable table = new DataTable("T");
            DataColumn<Int32> key = table.Columns.Add<Int32>("Key", false);
            table.Rows.Add(new Object[] { 1 });
            DataColumn late = table.Columns.Add("Late", typeof(String));
            Assert.True(late.IsEmpty());
            Assert.False(key.IsEmpty());
            table.Columns.Remove("Key");
            Assert.True(key.IsEmpty());
        }
        #endregion

        #region Public Methods - CopyColumnTo
        /// <summary>
        /// The column is created in the target with the same type, and values go across row by row, nulls included.
        /// </summary>
        [Fact]
        public void CopyColumnToCreatesTheColumnAndCopiesEveryValue()
        {
            DataTable source = BuildTable(new Object[] { 1, "a" }, new Object[] { 2, null }, new Object[] { 3, "c" });
            DataTable target = new DataTable("Target");
            target.Columns.Add<Int32>("Other");
            target.Rows.Add(new Object[] { 10 });
            target.Rows.Add(new Object[] { 20 });
            target.Rows.Add(new Object[] { 30 });
            DataColumn copied = source.CopyColumnTo(target, "Name");
            Assert.Same(copied, target.Columns["Name"]);
            Assert.Equal(typeof(String), copied.DataType);
            Assert.Equal("a", target.Rows[0].Get<String>("Name"));
            Assert.True(target.Rows[1].IsNull("Name"));
            Assert.Equal("c", target.Rows[2].Get<String>("Name"));
            Assert.Equal(10, target.Rows[0].Get<Int32>("Other"));
        }

        /// <summary>
        /// Rows are matched by visible position, so deleted rows on either side are skipped.
        /// </summary>
        [Fact]
        public void CopyColumnToMatchesVisibleRowsAcrossDeletedOnes()
        {
            DataTable source = BuildTable(new Object[] { 1, "a" }, new Object[] { 2, "gone" }, new Object[] { 3, "c" });
            source.Rows[1].Delete();
            DataTable target = BuildTable(new Object[] { 7, "x" }, new Object[] { 8, "y" }, new Object[] { 9, "z" });
            target.Rows[0].Delete();
            source.CopyColumnTo(target, "Key");
            Assert.Equal(1, target.Rows[0].Get<Int32>("Key"));
            Assert.Equal(3, target.Rows[1].Get<Int32>("Key"));
            Assert.Equal("y", target.Rows[0].Get<String>("Name"));
        }

        /// <summary>
        /// When the target already has the column, the values are written into it, converted to its type.
        /// </summary>
        [Fact]
        public void CopyColumnToWritesIntoAnExistingColumnOfAnotherType()
        {
            DataTable source = BuildTable(new Object[] { 1, "a" }, new Object[] { 2, "b" });
            DataTable target = new DataTable("Target");
            target.Columns.Add<Int64>("Key");
            target.Rows.Add(new Object[] { null });
            target.Rows.Add(new Object[] { null });
            source.CopyColumnTo(target, "key");
            Assert.Equal(1L, target.Rows[0].Get<Int64>("Key"));
            Assert.Equal(2L, target.Rows[1].Get<Int64>("Key"));
            Assert.Equal(1, target.Columns.Count);
        }

        /// <summary>
        /// Different row counts, an unknown column and copying into the same table are refused before anything changes.
        /// </summary>
        [Fact]
        public void CopyColumnToRefusesMismatchedTables()
        {
            DataTable source = BuildTable(new Object[] { 1, "a" }, new Object[] { 2, "b" });
            DataTable target = BuildTable(new Object[] { 1, "a" });
            ArgumentException countFailure = Assert.Throws<ArgumentException>(() => source.CopyColumnTo(target, "Name"));
            Assert.Contains("same number of rows", countFailure.Message);
            Assert.Throws<ArgumentException>(() => source.CopyColumnTo(BuildTable(new Object[] { 1, "a" }, new Object[] { 2, "b" }), "Missing"));
            Assert.Throws<ArgumentException>(() => source.CopyColumnTo(source, "Name"));
            Assert.Throws<ArgumentNullException>(() => source.CopyColumnTo(null, "Name"));
        }
        #endregion

        #region Public Methods - ChangeDataType
        /// <summary>
        /// The column keeps its name, position and nullability; values are converted the way any write converts them.
        /// </summary>
        [Fact]
        public void ChangeDataTypeConvertsInPlace()
        {
            DataTable table = new DataTable("T");
            table.Columns.Add<Int32>("Key", false);
            table.Columns.Add<String>("Count");
            table.Columns.Add<String>("Tail");
            table.Rows.Add(new Object[] { 1, "10", "t1" });
            table.Rows.Add(new Object[] { 2, null, "t2" });
            table.Rows.Add(new Object[] { 3, "30", "t3" });
            DataColumn changed = table.Columns.ChangeDataType("Count", typeof(Int32));
            Assert.Same(changed, table.Columns["Count"]);
            Assert.Equal(1, changed.Ordinal);
            Assert.Equal(typeof(Int32), changed.DataType);
            Assert.True(changed.AllowDBNull);
            Assert.Equal(10, table.Rows[0].Get<Int32>("Count"));
            Assert.True(table.Rows[1].IsNull("Count"));
            Assert.Equal(30, table.Rows[2].Get<Int32>("Count"));
            Assert.Equal("t3", table.Rows[2].Get<String>("Tail"));
            Assert.Equal(new String[] { "Key", "Count", "Tail" }, ColumnNames(table));
        }

        /// <summary>
        /// A converter decides each non-null value; returning null makes the cell null.
        /// </summary>
        [Fact]
        public void ChangeDataTypeUsesTheConverter()
        {
            DataTable table = BuildTable(new Object[] { 1, "yes" }, new Object[] { 2, "no" }, new Object[] { 3, "" }, new Object[] { 4, null });
            List<Object> seen = new List<Object>();
            table.Columns.ChangeDataType("Name", typeof(Boolean), value =>
            {
                seen.Add(value);
                String text = (String)value;
                if (text.Length == 0) { return null; }
                return text == "yes";
            });
            Assert.Equal(3, seen.Count);
            Assert.True(table.Rows[0].Get<Boolean>("Name"));
            Assert.False(table.Rows[1].Get<Boolean>("Name"));
            Assert.True(table.Rows[2].IsNull("Name"));
            Assert.True(table.Rows[3].IsNull("Name"));
        }

        /// <summary>
        /// A value that cannot be converted fails the whole change and leaves the old column, with its values, in place.
        /// </summary>
        [Fact]
        public void ChangeDataTypeLeavesTheTableUnchangedWhenAValueFails()
        {
            DataTable table = BuildTable(new Object[] { 1, "10" }, new Object[] { 2, "not a number" });
            DataColumn before = table.Columns["Name"];
            Assert.Throws<ArgumentException>(() => table.Columns.ChangeDataType("Name", typeof(Int32)));
            Assert.Same(before, table.Columns["Name"]);
            Assert.Same(table, before.Table);
            Assert.Equal("not a number", table.Rows[1].Get<String>("Name"));
        }

        /// <summary>
        /// Deleted rows are not converted, so a bad value in one cannot stop the change; new rows work afterwards.
        /// </summary>
        [Fact]
        public void ChangeDataTypeSkipsDeletedRows()
        {
            DataTable table = BuildTable(new Object[] { 1, "10" }, new Object[] { 2, "bad" }, new Object[] { 3, "30" });
            table.Rows[1].Delete();
            table.Columns.ChangeDataType("Name", typeof(Int64));
            Assert.Equal(2, table.Rows.Count);
            Assert.Equal(10L, table.Rows[0].Get<Int64>("Name"));
            Assert.Equal(30L, table.Rows[1].Get<Int64>("Name"));
            table.Rows.Add(new Object[] { 4, 40L });
            Assert.Equal(40L, table.Rows[2].Get<Int64>("Name"));
        }

        /// <summary>
        /// The same type is a no-op returning the same column; a Nullable type makes the new column nullable; a typed
        /// handle taken before the change keeps reading the old values and is no longer part of the table.
        /// </summary>
        [Fact]
        public void ChangeDataTypeSameTypeNullableTypeAndOldHandles()
        {
            DataTable table = new DataTable("T");
            DataColumn<Int32> key = table.Columns.Add<Int32>("Key", false);
            table.Rows.Add(new Object[] { 5 });
            Assert.Same(key, table.Columns.ChangeDataType("Key", typeof(Int32)));
            DataColumn changed = table.Columns.ChangeDataType("Key", typeof(Nullable<Int64>));
            Assert.True(changed.AllowDBNull);
            Assert.Equal(typeof(Int64), changed.DataType);
            Assert.Equal(5L, table.Rows[0].Get<Int64>("Key"));
            Assert.Equal(5, key.Get(0));
            Assert.Null(key.Table);
        }

        /// <summary>
        /// A searchable column stays searchable, over the converted values, and the definition carries across.
        /// </summary>
        [Fact]
        public void ChangeDataTypeKeepsSearchableAndDefinition()
        {
            DataTable table = BuildTable(new Object[] { 1, "7" }, new Object[] { 2, "8" }, new Object[] { 3, "7" });
            DataColumn name = table.Columns["Name"];
            name.Caption = "The name";
            name.ExtendedProperties["k"] = "v";
            name.DefaultValue = "9";
            name.MakeSearchable();
            DataColumn changed = table.Columns.ChangeDataType("Name", typeof(Int32));
            Assert.True(changed.IsSearchable);
            Assert.Equal("0,2", String.Join(",", changed.FindRowIndexes(7)));
            Assert.Equal("The name", changed.Caption);
            Assert.Equal("v", changed.ExtendedProperties["k"]);
            DataRow added = table.Rows.AddNewRow();
            Assert.Equal(9, added.Get<Int32>("Name"));
        }

        /// <summary>
        /// Arguments are checked.
        /// </summary>
        [Fact]
        public void ChangeDataTypeChecksArguments()
        {
            DataTable table = BuildTable(new Object[] { 1, "a" });
            Assert.Throws<ArgumentNullException>(() => table.Columns.ChangeDataType(null, typeof(Int32)));
            Assert.Throws<ArgumentNullException>(() => table.Columns.ChangeDataType("Name", null));
            Assert.Throws<ArgumentException>(() => table.Columns.ChangeDataType("Missing", typeof(Int32)));
        }
        #endregion

        #region Private Methods
        // Key (Int32, not null), Name (String).
        private static DataTable BuildTable(params Object[][] rows)
        {
            DataTable table = new DataTable("T");
            table.Columns.Add<Int32>("Key", false);
            table.Columns.Add<String>("Name");
            foreach (Object[] row in rows) { table.Rows.Add(row); }
            return table;
        }

        private static String[] ColumnNames(DataTable table)
        {
            String[] names = new String[table.Columns.Count];
            for (Int32 ordinal = 0; ordinal < names.Length; ordinal++) { names[ordinal] = table.Columns[ordinal].ColumnName; }
            return names;
        }
        #endregion
    }
}
