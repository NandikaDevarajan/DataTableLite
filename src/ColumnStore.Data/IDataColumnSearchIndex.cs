///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Hubstream (fork change, see FORK.md)
// Purpose: The maintenance contract between a typed column and its search index. The column calls it on every cell
//   write and on Clear, so the index always holds the column's current values.
// Design Considerations: Internal and keyed only by the column's element type, so DataColumn<T> can hold its index
//   without exposing it. Every write to a column goes through Set or SetNull (SetValue, CopyCell and the loader all
//   call them) and every clear goes through Clear, so no write can bypass the index.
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
        /// Moves a row from its old value to its new value after a cell write.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <param name="hadValue">False when the cell was null (or never written) before the write.</param>
        /// <param name="oldValue">The value before the write (ignored when <paramref name="hadValue"/> is false).</param>
        /// <param name="hasValue">False when the write set the cell to null.</param>
        /// <param name="newValue">The value written (ignored when <paramref name="hasValue"/> is false).</param>
        void OnWrite(Int32 rowIndex, Boolean hadValue, T oldValue, Boolean hasValue, T newValue);

        /// <summary>
        /// Forgets every row after the column's data was cleared.
        /// </summary>
        void OnClear();
        #endregion
    }
}
