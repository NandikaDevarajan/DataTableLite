///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: A searchable column: finds the rows whose cell has a given key without scanning the table. The key is the
//   cell value passed through a caller-supplied key selector and compared with a caller-supplied comparer, so the
//   caller decides what "equal" means (exact values, case-insensitive text, a normalised form, ...).
// Assumptions: Single-writer access, like the rest of the library; not thread safe. Row indices are PHYSICAL slots,
//   which are appended and never reused, so a row's slot is a stable identity and slot order is row order.
// Design Considerations: MAINTAINED ON WRITE. The column calls OnWrite for every cell write to a row the index already
//   holds, moving the row from its old key to its new one, so searching after a write costs nothing extra. Rows the
//   index does not hold yet - rows appended after it was last searched - are picked up with their current value on
//   the next search, which keeps appends (the common case) at zero index cost.
//   NULL CELLS ARE NOT INDEXED; FindNullRowIndexes scans for them. Rows appended without a write are null in a nullable
//   column, and tracking them would mean hooking row creation.
//   DELETED AND DETACHED ROWS stay in the buckets and are filtered out when results are returned, so Delete, Add and
//   NewRow need no index work. A detached row (NewRow) becomes visible the moment it is added.
//   SAFETY NET: the index remembers the column version it last saw. A version it did not see means a write reached the
//   column some other way; the index then rebuilds itself instead of answering from stale buckets.
//   Each key's rows are kept in ascending slot order, so results come back in row order.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;

namespace ColumnStore.Data
{
    /// <summary>
    /// An index on one column that finds rows by key. Create it with <see cref="DataColumn{T}.CreateSearchIndex{TKey}"/>.
    /// </summary>
    /// <typeparam name="T">The column's element type.</typeparam>
    /// <typeparam name="TKey">The key type produced by the key selector.</typeparam>
    public sealed class DataColumnSearchIndex<T, TKey> : IDataColumnSearchIndex<T>
    {
        #region Private Members
        // The indexed column.
        private readonly DataColumn<T> column;

        // Turns a cell value into its key.
        private readonly Func<T, TKey> keySelector;

        // Rows per key, each list in ascending physical slot order.
        private readonly Dictionary<TKey, List<Int32>> rowsByKey;

        // Physical slots 0 .. coveredRowCount - 1 are in the buckets.
        private Int32 coveredRowCount;

        // The column version the buckets reflect.
        private Int64 seenColumnVersion;
        #endregion

        #region Constructor / Destructor
        /// <summary>
        /// Creates an empty index. Rows already in the table are added on the first search.
        /// </summary>
        /// <param name="column">The indexed column.</param>
        /// <param name="keySelector">Turns a cell value into its key.</param>
        /// <param name="keyComparer">Compares keys; null for the key type's default comparer.</param>
        internal DataColumnSearchIndex(DataColumn<T> column, Func<T, TKey> keySelector, IEqualityComparer<TKey> keyComparer)
        {
            this.column = column ?? throw new ArgumentNullException(nameof(column));
            this.keySelector = keySelector ?? throw new ArgumentNullException(nameof(keySelector));
            this.rowsByKey = new Dictionary<TKey, List<Int32>>(keyComparer ?? EqualityComparer<TKey>.Default);
            this.seenColumnVersion = column.Version;
        }
        #endregion

        #region Public Properties
        /// <summary>The indexed column.</summary>
        public DataColumn<T> Column
        {
            get { return this.column; }
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// Physical slots of the live rows whose cell has the given key, in row order. A null key finds nothing; use
        /// <see cref="FindNullRowIndexes"/> for null cells.
        /// </summary>
        /// <param name="key">The key to look for.</param>
        /// <returns>Matching physical row indexes; empty when there are none.</returns>
        public IReadOnlyList<Int32> FindRowIndexes(TKey key)
        {
            EnsureCurrent();
            if (key == null) { return Array.Empty<Int32>(); }
            if (this.rowsByKey.TryGetValue(key, out List<Int32> rowIndexes) == false) { return Array.Empty<Int32>(); }
            return LiveRows(rowIndexes);
        }

        /// <summary>
        /// The live rows whose cell has the given key, in row order.
        /// </summary>
        /// <param name="key">The key to look for.</param>
        /// <returns>Matching rows; empty when there are none.</returns>
        public IReadOnlyList<DataRow> FindRows(TKey key)
        {
            IReadOnlyList<Int32> rowIndexes = FindRowIndexes(key);
            DataRow[] rows = new DataRow[rowIndexes.Count];
            for (Int32 position = 0; position < rowIndexes.Count; position++)
            {
                rows[position] = new DataRow(this.column.Table, rowIndexes[position]);
            }
            return rows;
        }

        /// <summary>
        /// Physical slots of the live rows whose cell is null, in row order. Null cells are not indexed, so this scans.
        /// </summary>
        /// <returns>Physical row indexes of null cells.</returns>
        public IReadOnlyList<Int32> FindNullRowIndexes()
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
        Boolean IDataColumnSearchIndex<T>.Covers(Int32 rowIndex)
        {
            return rowIndex >= 0 && rowIndex < this.coveredRowCount;
        }

        /// <inheritdoc/>
        void IDataColumnSearchIndex<T>.OnWrite(Int32 rowIndex, Boolean hadValue, T oldValue, Boolean hasValue, T newValue, Int64 columnVersion)
        {
            Boolean versionInStep = this.seenColumnVersion == columnVersion - 1;
            this.seenColumnVersion = columnVersion;
            if (versionInStep == false) { Invalidate(); return; }
            if (rowIndex < 0 || rowIndex >= this.coveredRowCount) { return; }
            if (hadValue) { RemoveRow(this.keySelector(oldValue), rowIndex); }
            if (hasValue) { AddRow(this.keySelector(newValue), rowIndex); }
        }

        /// <inheritdoc/>
        void IDataColumnSearchIndex<T>.OnClear(Int64 columnVersion)
        {
            this.rowsByKey.Clear();
            this.coveredRowCount = 0;
            this.seenColumnVersion = columnVersion;
        }
        #endregion

        #region Private Methods
        // Rebuilds when a write was missed, then picks up the rows appended since the last search.
        private void EnsureCurrent()
        {
            if (this.seenColumnVersion != this.column.Version)
            {
                Invalidate();
                this.seenColumnVersion = this.column.Version;
            }
            DataTable table = this.column.Table;
            if (table == null) { return; }
            Int32 physicalCount = table.Rows.PhysicalCount;
            for (Int32 rowIndex = this.coveredRowCount; rowIndex < physicalCount; rowIndex++)
            {
                if (TryReadCell(rowIndex, out T value)) { AddRow(this.keySelector(value), rowIndex); }
            }
            this.coveredRowCount = Math.Max(this.coveredRowCount, physicalCount);
        }

        // Drops every bucket; the next search re-reads all rows.
        private void Invalidate()
        {
            this.rowsByKey.Clear();
            this.coveredRowCount = 0;
        }

        // Reads a cell for indexing. A cell of a non-nullable column that was never written has no storage behind it
        // and holds the type's default value, which is what System.Data reports for it too.
        private Boolean TryReadCell(Int32 rowIndex, out T value)
        {
            value = default(T);
            if (this.column.IsNull(rowIndex)) { return false; }
            try
            {
                value = this.column.Get(rowIndex);
            }
            catch (IndexOutOfRangeException)
            {
                value = default(T);
            }
            return true;
        }

        private void AddRow(TKey key, Int32 rowIndex)
        {
            if (key == null) { return; }
            if (this.rowsByKey.TryGetValue(key, out List<Int32> rowIndexes) == false)
            {
                rowIndexes = new List<Int32>();
                this.rowsByKey.Add(key, rowIndexes);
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

        private void RemoveRow(TKey key, Int32 rowIndex)
        {
            if (key == null) { return; }
            if (this.rowsByKey.TryGetValue(key, out List<Int32> rowIndexes) == false) { return; }
            Int32 position = rowIndexes.BinarySearch(rowIndex);
            if (position < 0) { return; }
            rowIndexes.RemoveAt(position);
            if (rowIndexes.Count == 0) { this.rowsByKey.Remove(key); }
        }

        // The bucket's rows that are part of the table: deleted rows and rows not yet added (NewRow) are left out.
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
