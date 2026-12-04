///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The search index behind a searchable column: a dictionary from a cell value to the rows holding it, so
//   finding rows by value is a dictionary lookup instead of a table scan.
// Assumptions: Single-writer access, like the rest of the library; not thread safe. Row indices are PHYSICAL slots,
//   which are appended and never reused, so a row's slot is a stable identity and slot order is row order.
// Design Considerations: BUILT ONCE, MAINTAINED ON EVERY WRITE. Making a column searchable reads its current values
//   once. From then on every Set / SetNull on the column moves the row from its old value to its new value, and Clear
//   empties the index, so a search never rebuilds and never scans the indexed values.
//   NOT SEARCHABLE BY DEFAULT: a column pays for an index only after MakeSearchable, and a column without one pays a
//   single predictable null check per write.
//   NULL CELLS ARE NOT KEPT IN THE DICTIONARY; FindNullRowIndexes scans for them.
//   DELETED AND DETACHED ROWS stay in their lists and are filtered out when results are returned, so Delete, Add and
//   NewRow need no index work.
//   Each value's rows are kept in ascending slot order, so results come back in row order.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;

namespace ColumnStore.Data
{
    /// <summary>
    /// Value-to-rows index of one searchable column. Created by <see cref="DataColumn{T}.MakeSearchable(IEqualityComparer{T})"/>.
    /// </summary>
    /// <typeparam name="T">The column's element type.</typeparam>
    internal sealed class DataColumnSearchIndex<T> : IDataColumnSearchIndex<T>
    {
        #region Private Members
        // The indexed column.
        private readonly DataColumn<T> column;

        // Rows per value, each list in ascending physical slot order.
        private readonly Dictionary<T, List<Int32>> rowsByValue;
        #endregion

        #region Constructor / Destructor
        /// <summary>
        /// Creates the index and adds every row that already holds a value.
        /// </summary>
        /// <param name="column">The indexed column.</param>
        /// <param name="valueComparer">Compares values; null for the type's default comparer.</param>
        internal DataColumnSearchIndex(DataColumn<T> column, IEqualityComparer<T> valueComparer)
        {
            this.column = column ?? throw new ArgumentNullException(nameof(column));
            this.rowsByValue = new Dictionary<T, List<Int32>>(valueComparer ?? EqualityComparer<T>.Default);
            AddExistingRows();
        }
        #endregion

        #region Internal Methods
        /// <summary>
        /// Physical slots of the live rows holding the value, in row order.
        /// </summary>
        /// <param name="value">The value to look for; null finds nothing.</param>
        /// <returns>Matching physical row indexes; empty when there are none.</returns>
        internal IReadOnlyList<Int32> FindRowIndexes(T value)
        {
            if (value == null) { return Array.Empty<Int32>(); }
            if (this.rowsByValue.TryGetValue(value, out List<Int32> rowIndexes) == false) { return Array.Empty<Int32>(); }
            return LiveRows(rowIndexes);
        }

        /// <summary>
        /// Physical slots of the live rows whose cell is null, in row order. Null cells are not indexed, so this scans.
        /// </summary>
        /// <returns>Physical row indexes of null cells.</returns>
        internal IReadOnlyList<Int32> FindNullRowIndexes()
        {
            DataTable table = this.column.Table;
            if (table == null) { return Array.Empty<Int32>(); }
            List<Int32> rowIndexes = new List<Int32>();
            Int32 physicalCount = table.Rows.PhysicalCount;
            for (Int32 rowIndex = 0; rowIndex < physicalCount; rowIndex++)
            {
                if (table.Rows.IsDeleted(rowIndex)) { continue; }
                if (this.column.IsNull(rowIndex)) { rowIndexes.Add(rowIndex); }
            }
            return rowIndexes;
        }
        #endregion

        #region IDataColumnSearchIndex Implementation
        /// <inheritdoc/>
        void IDataColumnSearchIndex<T>.OnWrite(Int32 rowIndex, Boolean hadValue, T oldValue, Boolean hasValue, T newValue)
        {
            if (hadValue) { RemoveRow(oldValue, rowIndex); }
            if (hasValue) { AddRow(newValue, rowIndex); }
        }

        /// <inheritdoc/>
        void IDataColumnSearchIndex<T>.OnClear()
        {
            this.rowsByValue.Clear();
        }
        #endregion

        #region Private Methods
        // Reads every row the column already holds a value for. Runs once, when the column is made searchable.
        private void AddExistingRows()
        {
            DataTable table = this.column.Table;
            if (table == null) { return; }
            Int32 physicalCount = table.Rows.PhysicalCount;
            for (Int32 rowIndex = 0; rowIndex < physicalCount; rowIndex++)
            {
                if (this.column.TryReadStoredValue(rowIndex, out T value)) { AddRow(value, rowIndex); }
            }
        }

        private void AddRow(T value, Int32 rowIndex)
        {
            if (value == null) { return; }
            if (this.rowsByValue.TryGetValue(value, out List<Int32> rowIndexes) == false)
            {
                rowIndexes = new List<Int32>();
                this.rowsByValue.Add(value, rowIndexes);
            }
            if (rowIndexes.Count == 0 || rowIndexes[rowIndexes.Count - 1] < rowIndex)
            {
                rowIndexes.Add(rowIndex);
                return;
            }
            Int32 position = rowIndexes.BinarySearch(rowIndex);
            if (position >= 0) { return; }
            rowIndexes.Insert(~position, rowIndex);
        }

        private void RemoveRow(T value, Int32 rowIndex)
        {
            if (value == null) { return; }
            if (this.rowsByValue.TryGetValue(value, out List<Int32> rowIndexes) == false) { return; }
            Int32 position = rowIndexes.BinarySearch(rowIndex);
            if (position < 0) { return; }
            rowIndexes.RemoveAt(position);
            if (rowIndexes.Count == 0) { this.rowsByValue.Remove(value); }
        }

        // The list's rows that are part of the table: deleted rows and rows not yet added (NewRow) are left out.
        private IReadOnlyList<Int32> LiveRows(List<Int32> rowIndexes)
        {
            DataTable table = this.column.Table;
            if (table == null) { return Array.Empty<Int32>(); }
            if (table.Rows.DeletedCount == 0) { return rowIndexes.ToArray(); }
            List<Int32> liveRows = new List<Int32>(rowIndexes.Count);
            foreach (Int32 rowIndex in rowIndexes)
            {
                if (table.Rows.IsDeleted(rowIndex) == false) { liveRows.Add(rowIndex); }
            }
            return liveRows;
        }
        #endregion
    }
}
