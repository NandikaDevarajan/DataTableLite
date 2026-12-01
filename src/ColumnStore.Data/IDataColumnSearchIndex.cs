///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The maintenance contract between a typed column and its search index. The column calls it on every cell
//   write and on Clear, so the index follows the data without being rebuilt.
// Design Considerations: Internal and keyed only by the column's element type, so DataColumn<T> can hold an index
//   whose key type it does not know (DataColumnSearchIndex<T, TKey>).
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;

namespace ColumnStore.Data
{
    /// <summary>
    /// Keeps a search index current as its column is written.
    /// </summary>
    /// <typeparam name="T">The column's element type.</typeparam>
    internal interface IDataColumnSearchIndex<T>
    {
        #region Methods
        /// <summary>
        /// True when the index already holds the given row, so a write to it must move the row between keys. Rows the
        /// index does not hold yet are picked up, with their current value, the next time the index is searched.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <returns>True when the row is indexed.</returns>
        Boolean Covers(Int32 rowIndex);

        /// <summary>
        /// Moves a row from its old key to its new key after a cell write.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <param name="hadValue">False when the cell was null before the write.</param>
        /// <param name="oldValue">The value before the write (ignored when <paramref name="hadValue"/> is false).</param>
        /// <param name="hasValue">False when the write set the cell to null.</param>
        /// <param name="newValue">The value written (ignored when <paramref name="hasValue"/> is false).</param>
        /// <param name="columnVersion">The column's version after the write.</param>
        void OnWrite(Int32 rowIndex, Boolean hadValue, T oldValue, Boolean hasValue, T newValue, Int64 columnVersion);

        /// <summary>
        /// Forgets every row after the column's data was cleared.
        /// </summary>
        /// <param name="columnVersion">The column's version after the clear.</param>
        void OnClear(Int64 columnVersion);
        #endregion
    }
}
