///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
// Author: Nandika
// Purpose: Please read readme.txt in this folder to understand the fundamentals behind this approach
// Purpose: One strongly typed column: a value store plus, for a nullable column, one bit per row of null tracking.
//   This is the type that makes the library's promise concrete - once a caller holds a DataColumn<T>, reading or
//   writing a cell is an array index and a bit test, with no boxing, no cast and no type dispatch of any kind.
// Assumptions: Single-writer access; not thread safe. Row indices are PHYSICAL storage slots - logical row positions
//   are translated by the row layer before they get here. T is never Nullable<T>: a nullable Int32 column is
//   DataColumn<Int32> with AllowDBNull true, so the value array stays four bytes per row.
// Design Considerations: CONSTRUCTION IS FACTORY-ONLY (constructors are internal), which coding standard section 4
//   permits when the reason is documented here. The reason is FR-3: bit-packed Boolean columns must be a structural
//   guarantee, not a convention. All storage comes from DataColumnStorageFactory, so no code path - generic,
//   reflective or otherwise - can produce a Boolean column that spends a byte per row. Use
//   DataColumnCollection.Add<T> or DataColumnFactory.Create.
//   NULL TRACKING IS "IS NULL": a SET bit means the cell is null, exactly as 03_Design.md section 1.3 specifies.
//   The point of that sense is that real data is overwhelmingly non-null, so the common path should not have to write
//   to the bitmap at all. Set therefore READS the null bit and clears it only when it is actually set - a load the
//   branch predictor gets right every time, instead of a store that dirties a cache line. For a nullable column that
//   never actually receives a null, the bitmap's word list is never grown: zero words allocated, zero writes.
//   IT IS NOT SAFE TO SKIP THE BITMAP ENTIRELY ON Set. Writing a value over a cell that was previously set null must
//   clear that cell's bit, or the cell keeps reading as null while holding a value. The conditional clear below is
//   what makes "usually skip the write" correct rather than merely fast.
//   THE PROBLEM THAT SENSE CREATES, AND HOW IT IS SOLVED. With no bit set for an untouched cell, an unwritten cell
//   would read as NOT null - so Get would hand back default(T), and for a reference type it would hand back an actual
//   null reference while claiming the cell has a value. That is not merely a compatibility wart: the table-valued
//   parameter writer would then call SqlDataRecord.SetString with a null, which throws a NullReferenceException from
//   inside Microsoft.Data.SqlClient. So the column also tracks highestWrittenRowIndex, the highest row it has ever
//   been asked to write. Any row above that watermark is null by definition - no bitmap lookup, no bit ever written -
//   and any row at or below it is decided by the bitmap. Creating a row therefore still costs nothing per column,
//   and an unpopulated cell still reads as null exactly as System.Data.DataTable reports DBNull.
//   The watermark would be an approximation in exactly one case - a caller who writes a HIGH row index and leaves
//   LOWER ones untouched, whose cells would sit below the watermark with no null bit and read as default(T) - so
//   advancing the watermark marks every row it jumps over as null. That closes the case completely and costs nothing
//   where it does not arise: sequential population, which is every loader, every Rows.Add and every
//   append-then-fill loop, jumps over no rows at all, so the fill loop never runs.
//   Get throws on a null cell rather than returning default(T) (FR-9): silently turning a null into zero is the class
//   of bug that survives into production. GetOrDefault and GetNullable in DataColumnExtensions serve callers who want
//   the other behaviour, explicitly.
//   See 03_Design.md section 2.2.
///////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;

using ColumnStore.Data.Storage;

namespace ColumnStore.Data
{
    /// <summary>
    /// A strongly typed, column-oriented store for one column of a <see cref="DataTable"/>.
    /// </summary>
    /// <typeparam name="T">The column's element type. Never <see cref="System.Nullable{T}"/>.</typeparam>
    public sealed class DataColumn<T> : DataColumn, IDataColumn<T>
    {
        #region Private Constants
        // Watermark value meaning the column has never been written at any row, so every row is null.
        private const Int32 NEVER_WRITTEN = -1;
        #endregion

        #region Private Members
        // Whether cells may be null. Changed only through AllowDBNull, which also creates or drops nullFlags, so the
        // two are never out of step - and the hot path still branches on a null field reference the CPU predicts
        // perfectly, because within one load or one loop neither ever changes.
        private Boolean allowNull;

        // The value store: chunked arrays for every type except Boolean, which gets bit-packed storage.
        private readonly IDataColumnStorage<T> valueStorage;

        // One bit per row, SET when the cell IS NULL. A null reference for a non-nullable column, which therefore
        // pays no memory and no work for null tracking at all. See this file's header for why the sense is "is
        // null": it is what lets a non-null write skip the bitmap store entirely.
        private BitmapColumnStorage nullFlags;

        // Highest row index this column has ever been written at, or -1 when it has never been written. Rows above
        // it were never touched and are therefore null, which is what lets row creation cost nothing per column
        // while an unpopulated cell still reads as null. Only meaningful when nullFlags is present.
        private Int32 highestWrittenRowIndex;

        // The column's search index, or null when it has none. Checked once per write; a column without an index pays
        // one predictable branch and nothing else.
        private DataColumnSearchIndex<T> searchIndex;
        #endregion

        #region Constructor / Destructor
        /// <summary>
        /// Creates a column with the storage recommended for <typeparamref name="T"/>. Internal by design - see this
        /// file's header; use <see cref="DataColumnCollection.Add{T}(String, Boolean)"/> or
        /// <see cref="DataColumnFactory.Create"/>.
        /// </summary>
        /// <param name="name">The column name.</param>
        /// <param name="allowNull">Whether cells may be null.</param>
        internal DataColumn(String name, Boolean allowNull)
            : base(name)
        {
            Contract.Assert(String.IsNullOrWhiteSpace(name) == false, "Column name must be supplied; DataColumnCollection validates it for public callers.");
            this.allowNull = allowNull;
            this.valueStorage = DataColumnStorageFactory.Create<T>();
            if (allowNull) { this.nullFlags = new BitmapColumnStorage(); }
            else { this.nullFlags = null; }
            this.highestWrittenRowIndex = NEVER_WRITTEN;
        }

        /// <summary>
        /// Creates a column with an explicit chunk row count, for unusual access patterns and for tests that need to
        /// force chunk-boundary conditions at small row counts. Internal by design - see this file's header.
        /// </summary>
        /// <param name="name">The column name.</param>
        /// <param name="allowNull">Whether cells may be null.</param>
        /// <param name="chunkRowCount">Rows per storage chunk. Must be a positive power of two.</param>
        internal DataColumn(String name, Boolean allowNull, Int32 chunkRowCount)
            : base(name)
        {
            Contract.Assert(String.IsNullOrWhiteSpace(name) == false, "Column name must be supplied; DataColumnCollection validates it for public callers.");
            this.allowNull = allowNull;
            this.valueStorage = DataColumnStorageFactory.Create<T>(chunkRowCount);
            if (allowNull) { this.nullFlags = new BitmapColumnStorage(); }
            else { this.nullFlags = null; }
            this.highestWrittenRowIndex = NEVER_WRITTEN;
        }
        #endregion

        #region Internal Properties
        /// <summary>
        /// The underlying value store. Exposed to the test assembly so the "Boolean columns are always bit-packed"
        /// guarantee (FR-3) can be asserted structurally rather than inferred from memory measurements.
        /// </summary>
        internal IDataColumnStorage<T> ValueStorage
        {
            get { return this.valueStorage; }
        }

        /// <summary>
        /// The is-null bitmap, or a null reference for a non-nullable column. A set bit means that row's cell is
        /// null. Exposed to the test assembly for the same reason as <see cref="ValueStorage"/>.
        /// </summary>
        internal BitmapColumnStorage NullFlags
        {
            get { return this.nullFlags; }
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// Returns the typed cell value. This is the fast path: no boxing, no cast, no type check.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <returns>The stored value.</returns>
        /// <exception cref="InvalidOperationException">The cell is null.</exception>
        /// <exception cref="IndexOutOfRangeException">The index is negative, or beyond this column's storage.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Get(Int32 rowIndex)
        {
            if (this.nullFlags != null)
            {
                Boolean isNull = rowIndex > this.highestWrittenRowIndex || this.nullFlags.Get(rowIndex);
                if (isNull) { throw new InvalidOperationException($"Column '{this.ColumnName}' is null at row index {rowIndex}. Test IsNull first, or use GetOrDefault."); }
            }
            return this.valueStorage.Get(rowIndex);
        }

        /// <summary>
        /// Stores a typed cell value, clearing the cell's null flag if it had one. This is the fast path: no boxing,
        /// no cast, no type check, and - for the overwhelmingly common case of writing a value into a cell that was
        /// not already null - no write to the null bitmap either.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <param name="value">The value to store.</param>
        /// <exception cref="IndexOutOfRangeException">The index is negative.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(Int32 rowIndex, T value)
        {
            if (this.searchIndex != null)
            {
                SetAndMaintainIndex(rowIndex, value);
                return;
            }
            SetCell(rowIndex, value);
        }

        /// <summary>
        /// Sets the cell to null.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <exception cref="InvalidOperationException">The column does not allow null.</exception>
        /// <exception cref="IndexOutOfRangeException">The index is negative.</exception>
        public void SetNull(Int32 rowIndex)
        {
            if (this.searchIndex != null)
            {
                SetNullAndMaintainIndex(rowIndex);
                return;
            }
            SetNullCell(rowIndex);
        }

        /// <summary>
        /// True when the column is searchable (see <see cref="MakeSearchable(IEqualityComparer{T})"/>).
        /// </summary>
        public override Boolean IsSearchable
        {
            get { return this.searchIndex != null; }
        }

        /// <summary>
        /// Makes the column searchable with the type's default equality.
        /// </summary>
        public override void MakeSearchable()
        {
            MakeSearchable(null);
        }

        /// <summary>
        /// Makes the column searchable: builds a value-to-rows index from the rows the table holds now and keeps it
        /// current on every write, so <see cref="FindRows(T)"/> is a lookup instead of a scan. Calling it again
        /// replaces the index (for example to change the comparer).
        /// </summary>
        /// <param name="valueComparer">Compares values, e.g. <see cref="StringComparer.OrdinalIgnoreCase"/> for
        /// case-insensitive text; null for the type's default comparer.</param>
        public void MakeSearchable(IEqualityComparer<T> valueComparer)
        {
            this.searchIndex = new DataColumnSearchIndex<T>(this, valueComparer);
        }

        /// <summary>
        /// Stops maintaining the column's index. Writes no longer pay for it; searching throws until the column is made
        /// searchable again.
        /// </summary>
        public override void RemoveSearchable()
        {
            this.searchIndex = null;
        }

        /// <summary>
        /// Physical slots of the live rows holding the value, in row order.
        /// </summary>
        /// <param name="value">The value to look for; null finds nothing (use <see cref="FindNullRowIndexes"/>).</param>
        /// <returns>Matching physical row indexes; empty when there are none.</returns>
        /// <exception cref="InvalidOperationException">The column is not searchable.</exception>
        public IReadOnlyList<Int32> FindRowIndexes(T value)
        {
            return RequireSearchIndex().FindRowIndexes(value);
        }

        /// <summary>
        /// The live rows holding the value, in row order.
        /// </summary>
        /// <param name="value">The value to look for; null finds nothing.</param>
        /// <returns>Matching rows; empty when there are none.</returns>
        /// <exception cref="InvalidOperationException">The column is not searchable.</exception>
        public IReadOnlyList<DataRow> FindRows(T value)
        {
            return ToRows(FindRowIndexes(value));
        }

        /// <summary>
        /// Physical slots of the live rows whose cell is null, in row order. Null cells are not indexed, so this scans.
        /// </summary>
        /// <returns>Physical row indexes of null cells.</returns>
        /// <exception cref="InvalidOperationException">The column is not searchable.</exception>
        public IReadOnlyList<Int32> FindNullRowIndexes()
        {
            return RequireSearchIndex().FindNullRowIndexes();
        }

        /// <summary>
        /// Physical slots of the live rows holding the value, in row order. Null or <see cref="DBNull"/> finds the null
        /// cells; a value of another type is converted to the column's type first, and a value that cannot be
        /// converted finds nothing.
        /// </summary>
        /// <param name="value">The value to look for.</param>
        /// <returns>Matching physical row indexes; empty when there are none.</returns>
        /// <exception cref="InvalidOperationException">The column is not searchable.</exception>
        public override IReadOnlyList<Int32> FindRowIndexes(Object value)
        {
            DataColumnSearchIndex<T> index = RequireSearchIndex();
            if (value == null || value is DBNull) { return index.FindNullRowIndexes(); }
            if (value is T typedValue) { return index.FindRowIndexes(typedValue); }
            try
            {
                return index.FindRowIndexes(ConvertToColumnType(value));
            }
            catch (ArgumentException)
            {
                return Array.Empty<Int32>();
            }
        }

        // The write itself: the original Set.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetCell(Int32 rowIndex, T value)
        {
            this.valueStorage.Set(rowIndex, value);
            if (this.nullFlags != null)
            {
                // Advance the watermark, then read the bit and clear it only if it was actually set. Skipping the
                // bitmap altogether would be faster still and would be wrong: a value written over a previously-null
                // cell has to clear that cell's bit, or the cell reads as null while holding a value. A load that
                // almost always finds a zero bit is far cheaper than an unconditional store, and for a column that
                // never receives a null the bitmap's word list is never allocated at all.
                if (rowIndex > this.highestWrittenRowIndex)
                {
                    if (rowIndex > this.highestWrittenRowIndex + 1) { MarkSkippedRowsNull(rowIndex); }
                    this.highestWrittenRowIndex = rowIndex;
                }
                Boolean wasNull = this.nullFlags.Get(rowIndex);
                if (wasNull) { this.nullFlags.Set(rowIndex, false); }
            }
        }

        // The null write itself: the original SetNull.
        private void SetNullCell(Int32 rowIndex)
        {
            if (this.nullFlags == null) { throw new InvalidOperationException($"Column '{this.ColumnName}' does not allow null values."); }
            this.nullFlags.Set(rowIndex, true);
            if (rowIndex > this.highestWrittenRowIndex)
            {
                if (rowIndex > this.highestWrittenRowIndex + 1) { MarkSkippedRowsNull(rowIndex); }
                this.highestWrittenRowIndex = rowIndex;
            }
            // Only value types can be abandoned in place. A T that holds references must be overwritten, or the
            // column would keep the old object alive for as long as the table exists. IsReferenceOrContainsReferences
            // is a JIT-time constant, so the branch disappears entirely for the instantiation that does not need it.
            if (Bits.HoldsReferences<T>())
            {
                this.valueStorage.Set(rowIndex, default(T));
            }
        }

        /// <summary>
        /// True when the cell holds no value. Always false for a column that does not allow null.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <returns>True when the cell is null.</returns>
        /// <exception cref="IndexOutOfRangeException">The index is negative.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override Boolean IsNull(Int32 rowIndex)
        {
            if (rowIndex < 0) { throw new IndexOutOfRangeException($"Row Index: {rowIndex}"); }
            if (this.nullFlags == null) { return false; }
            if (rowIndex > this.highestWrittenRowIndex) { return true; }
            return this.nullFlags.Get(rowIndex);
        }

        /// <summary>
        /// Copies one cell from one physical row slot to another without boxing, preserving nullness.
        /// </summary>
        /// <param name="sourceRowIndex">Physical row index to copy from.</param>
        /// <param name="targetRowIndex">Physical row index to copy to.</param>
        public override void CopyCell(Int32 sourceRowIndex, Int32 targetRowIndex)
        {
            if (IsNull(sourceRowIndex))
            {
                SetNull(targetRowIndex);
                return;
            }
            Set(targetRowIndex, Get(sourceRowIndex));
        }

        /// <summary>
        /// Returns the cell value boxed as an <see cref="Object"/>, or null when the cell is null. Compatibility
        /// surface for <see cref="System.Data.DataTable"/>-shaped code; boxes value types on every call.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <returns>The boxed value, or null.</returns>
        public override Object GetValue(Int32 rowIndex)
        {
            if (this.nullFlags != null)
            {
                Boolean isNull = rowIndex > this.highestWrittenRowIndex || this.nullFlags.Get(rowIndex);
                if (isNull) { return null; }
            }
            T value = this.valueStorage.Get(rowIndex);
            return value;
        }

        /// <summary>
        /// Sets the cell from an <see cref="Object"/>. Null and <see cref="DBNull"/> set the cell to null; a value of
        /// the column's own type is stored directly; a convertible value of any other type is converted using the
        /// invariant culture.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <param name="value">The value to store.</param>
        /// <exception cref="ArgumentException">The value is neither of the column's type nor convertible to it.</exception>
        /// <exception cref="InvalidOperationException">The value is null and the column does not allow null.</exception>
        public override void SetValue(Int32 rowIndex, Object value)
        {
            if (value == null || value is DBNull)
            {
                SetNull(rowIndex);
                return;
            }
            if (value is T typedValue)
            {
                Set(rowIndex, typedValue);
                return;
            }
            T convertedValue = ConvertToColumnType(value);
            Set(rowIndex, convertedValue);
        }

        /// <summary>
        /// Releases all of this column's data, including its null tracking. Name, type and nullability are unaffected.
        /// </summary>
        public override void Clear()
        {
            this.valueStorage.Clear();
            if (this.nullFlags != null) { this.nullFlags.Clear(); }
            this.highestWrittenRowIndex = NEVER_WRITTEN;
            IDataColumnSearchIndex<T> index = this.searchIndex;
            if (index != null) { index.OnClear(); }
        }
        #endregion

        #region Protected Methods
        /// <summary>
        /// Returns the column's element type.
        /// </summary>
        /// <returns>Always <typeparamref name="T"/>.</returns>
        protected override Type GetDataType()
        {
            return typeof(T);
        }

        /// <summary>
        /// Returns whether cells of this column may be null.
        /// </summary>
        /// <returns>True when nulls are allowed.</returns>
        protected override Boolean GetAllowDBNull()
        {
            return this.allowNull;
        }

        /// <summary>
        /// Turns null tracking on or off. Switching it on materialises the bitmap and places the watermark past every
        /// row that already exists, so those rows keep reading as the values they hold rather than becoming null.
        /// Switching it off scans for nulls first and refuses if it finds one, as System.Data.DataColumn does.
        /// </summary>
        /// <param name="allowNullValues">Whether nulls should be allowed.</param>
        /// <exception cref="InvalidOperationException">Turned off while the column holds a null.</exception>
        protected override void SetAllowDBNull(Boolean allowNullValues)
        {
            if (allowNullValues == this.allowNull) { return; }
            if (allowNullValues)
            {
                this.nullFlags = new BitmapColumnStorage();
                this.highestWrittenRowIndex = ExistingPhysicalRowCount() - 1;
                this.allowNull = true;
                return;
            }
            Int32 firstNullRowIndex = FindFirstNullRow();
            if (firstNullRowIndex >= 0) { throw new InvalidOperationException($"Column '{this.ColumnName}' cannot stop allowing nulls: row {firstNullRowIndex} is null. Replace the null values first."); }
            this.nullFlags = null;
            this.allowNull = false;
        }

        /// <summary>
        /// Rejects a default value the column could never store, so the failure surfaces where the mistake was made.
        /// </summary>
        /// <param name="value">The proposed default.</param>
        /// <exception cref="ArgumentException">The value is not of this column's type and is not convertible to it.</exception>
        protected override void ValidateDefaultValue(Object value)
        {
            if (value is T) { return; }
            ConvertToColumnType(value);
        }
        #endregion

        #region Private Methods for the Search Index
        // Set on a searchable column: captures the old value, writes, then moves the row to its new value. Kept out of
        // Set so a column that is not searchable never pays for it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SetAndMaintainIndex(Int32 rowIndex, T value)
        {
            IDataColumnSearchIndex<T> index = this.searchIndex;
            Boolean hadValue = TryReadStoredValue(rowIndex, out T oldValue);
            SetCell(rowIndex, value);
            index.OnWrite(rowIndex, hadValue, oldValue, true, value);
        }

        // SetNull on a searchable column: the row leaves its old value.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SetNullAndMaintainIndex(Int32 rowIndex)
        {
            IDataColumnSearchIndex<T> index = this.searchIndex;
            Boolean hadValue = TryReadStoredValue(rowIndex, out T oldValue);
            SetNullCell(rowIndex);
            index.OnWrite(rowIndex, hadValue, oldValue, false, default(T));
        }

        // The index, or a clear error when the column is not searchable.
        private DataColumnSearchIndex<T> RequireSearchIndex()
        {
            DataColumnSearchIndex<T> index = this.searchIndex;
            if (index == null) { throw new InvalidOperationException($"Column '{this.ColumnName}' is not searchable. Call MakeSearchable first."); }
            return index;
        }

        // Row views for physical slots.
        private IReadOnlyList<DataRow> ToRows(IReadOnlyList<Int32> rowIndexes)
        {
            DataRow[] rows = new DataRow[rowIndexes.Count];
            for (Int32 position = 0; position < rowIndexes.Count; position++)
            {
                rows[position] = new DataRow(this.Table, rowIndexes[position]);
            }
            return rows;
        }
        #endregion

        #region Internal Methods for the Search Index
        /// <summary>
        /// The stored value of a cell, for the index. False for a null cell. A cell of a non-nullable column that was
        /// never written has no storage behind it; it reads as not stored, because no write ever put a value there.
        /// </summary>
        /// <param name="rowIndex">Physical row index.</param>
        /// <param name="value">The stored value.</param>
        /// <returns>True when the cell holds a written value.</returns>
        internal Boolean TryReadStoredValue(Int32 rowIndex, out T value)
        {
            value = default(T);
            if (IsNull(rowIndex)) { return false; }
            try
            {
                value = this.valueStorage.Get(rowIndex);
            }
            catch (IndexOutOfRangeException)
            {
                return false;
            }
            return true;
        }
        #endregion

        #region Internal Methods for Filtering, Sorting and Copying
        /// <summary>
        /// Builds the per-row test for one filter comparison. See <see cref="DataColumn.CreateFilterComparison"/>.
        /// </summary>
        /// <param name="comparisonOperator">The comparison.</param>
        /// <param name="literal">The literal: a String, a Decimal or a Boolean.</param>
        /// <param name="culture">The culture String cells are compared in.</param>
        /// <returns>For a physical row index: true or false, or null when the cell is null.</returns>
        /// <exception cref="EvaluateException">The literal cannot be converted to this column's type, or values of this
        /// type cannot be compared.</exception>
        internal override Func<Int32, Nullable<Boolean>> CreateFilterComparison(FilterComparisonOperator comparisonOperator, Object literal, CultureInfo culture)
        {
            Comparison<T> compareValues = CreateValueComparison(culture);
            if (literal is Decimal number && IsNumericType(typeof(T)) && FitsColumnType(number) == false)
            {
                // A number the column's type cannot hold exactly - 2.5 against an Int32 column, or one beyond its
                // range - is compared as a Decimal, so it simply matches nothing for "=", as in System.Data.
                return rowIndex =>
                {
                    if (IsNull(rowIndex)) { return null; }
                    Decimal cellValue = Convert.ToDecimal(Get(rowIndex), CultureInfo.InvariantCulture);
                    return DataTableFilter.Matches(comparisonOperator, cellValue.CompareTo(number));
                };
            }
            T operand = ConvertFilterLiteral(comparisonOperator, literal);
            return rowIndex =>
            {
                if (IsNull(rowIndex)) { return null; }
                return DataTableFilter.Matches(comparisonOperator, compareValues(Get(rowIndex), operand));
            };
        }

        /// <summary>
        /// Builds a comparison of two rows by this column's cells, null first. See
        /// <see cref="DataColumn.CreateRowComparison"/>.
        /// </summary>
        /// <param name="culture">The culture String cells are compared in.</param>
        /// <returns>A comparison of two physical row indexes.</returns>
        internal override Comparison<Int32> CreateRowComparison(CultureInfo culture)
        {
            Comparison<T> compareValues = CreateValueComparison(culture);
            return (leftRowIndex, rightRowIndex) =>
            {
                Boolean leftIsNull = IsNull(leftRowIndex);
                Boolean rightIsNull = IsNull(rightRowIndex);
                if (leftIsNull) { return rightIsNull ? 0 : -1; }
                if (rightIsNull) { return 1; }
                return compareValues(Get(leftRowIndex), Get(rightRowIndex));
            };
        }

        /// <summary>
        /// Copies one cell into a cell of another column; without boxing when the target holds the same type.
        /// </summary>
        /// <param name="sourceRowIndex">Physical row index in this column.</param>
        /// <param name="targetColumn">The column to write to.</param>
        /// <param name="targetRowIndex">Physical row index in the target column.</param>
        internal override void CopyCellTo(Int32 sourceRowIndex, DataColumn targetColumn, Int32 targetRowIndex)
        {
            if (targetColumn is DataColumn<T> typedTarget)
            {
                if (IsNull(sourceRowIndex))
                {
                    typedTarget.SetNull(targetRowIndex);
                    return;
                }
                typedTarget.Set(targetRowIndex, Get(sourceRowIndex));
                return;
            }
            base.CopyCellTo(sourceRowIndex, targetColumn, targetRowIndex);
        }
        #endregion

        #region Private Methods for Filtering and Sorting
        // How two values of this column compare. A String is compared the way System.Data compares one when the table is
        // not case sensitive (its default, and the only mode this library has): in the table's culture, ignoring case,
        // kana type and width, and ignoring trailing spaces. Everything else uses its own ordering.
        private Comparison<T> CreateValueComparison(CultureInfo culture)
        {
            if (typeof(T) == typeof(String))
            {
                CompareInfo compareInfo = culture.CompareInfo;
                Comparison<String> compareText = (left, right) => CompareText(left, right, compareInfo);
                return (Comparison<T>)(Object)compareText;
            }
            Boolean comparable = typeof(IComparable<T>).IsAssignableFrom(typeof(T)) || typeof(IComparable).IsAssignableFrom(typeof(T));
            if (comparable == false) { throw new EvaluateException($"Column '{this.ColumnName}' holds {typeof(T).FullName}, whose values cannot be compared in a filter or a sort."); }
            Comparer<T> comparer = Comparer<T>.Default;
            return comparer.Compare;
        }

        // System.Data's string comparison: trailing spaces (and ideographic spaces) do not count.
        private static Int32 CompareText(String left, String right, CompareInfo compareInfo)
        {
            Int32 leftLength = TrimmedLength(left);
            Int32 rightLength = TrimmedLength(right);
            return compareInfo.Compare(left, 0, leftLength, right, 0, rightLength, CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth);
        }

        private static Int32 TrimmedLength(String text)
        {
            Int32 length = text.Length;
            while (length > 0 && (text[length - 1] == ' ' || text[length - 1] == '\u3000')) { length = length - 1; }
            return length;
        }

        // Converts the filter's literal to T once. A String column takes a number or a Boolean as its invariant text.
        private T ConvertFilterLiteral(FilterComparisonOperator comparisonOperator, Object literal)
        {
            if (literal is T typedLiteral) { return typedLiteral; }
            if (typeof(T) == typeof(String)) { return (T)(Object)Convert.ToString(literal, CultureInfo.InvariantCulture); }
            try
            {
                return ConvertToColumnType(literal);
            }
            catch (ArgumentException conversionFailure)
            {
                throw new EvaluateException($"Cannot perform '{DataTableFilter.Describe(comparisonOperator)}' operation on column '{this.ColumnName}' ({typeof(T).FullName}) and the value {literal} ({literal.GetType().FullName}).", conversionFailure);
            }
        }

        // True when the number converts to T and back without changing.
        private static Boolean FitsColumnType(Decimal number)
        {
            try
            {
                Object converted = Convert.ChangeType(number, typeof(T), CultureInfo.InvariantCulture);
                return Convert.ToDecimal(converted, CultureInfo.InvariantCulture) == number;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static Boolean IsNumericType(Type type)
        {
            return type == typeof(Byte) || type == typeof(SByte) || type == typeof(Int16) || type == typeof(UInt16)
                || type == typeof(Int32) || type == typeof(UInt32) || type == typeof(Int64) || type == typeof(UInt64)
                || type == typeof(Decimal) || type == typeof(Double) || type == typeof(Single);
        }
        #endregion

        #region Private Methods
        // Marks every row between the watermark and a row about to be written as null, because those rows were
        // appended and then skipped by this column, and a skipped cell IS null.
        //
        // This is what makes the watermark exact rather than an approximation. The watermark alone says "above me is
        // null", which is right for sequential population but leaves a cell that was jumped over reading as
        // default(T) once a later row pushes the watermark past it - a row appended, left partly unwritten, and only
        // noticed as wrong when some later row wrote the same column. Deliberately NOT inlined into Set: the gap is
        // empty on every sequential write, so the caller only tests whether this needs calling and the loop stays out
        // of the hot path entirely.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MarkSkippedRowsNull(Int32 rowIndexAboutToBeWritten)
        {
            for (Int32 skippedRowIndex = this.highestWrittenRowIndex + 1; skippedRowIndex < rowIndexAboutToBeWritten; skippedRowIndex++)
            {
                this.nullFlags.Set(skippedRowIndex, true);
            }
        }

        // How many physical row slots the owning table holds, or zero for a column that belongs to no table. Used only
        // when nullability is switched on, to place the watermark past rows that already carry values.
        private Int32 ExistingPhysicalRowCount()
        {
            DataTable owningTable = Table;
            if (owningTable == null) { return 0; }
            return owningTable.Rows.PhysicalCount;
        }

        // The first physical row whose cell is null, or -1 when none is. Only ever called when nullability is being
        // switched off, which is a schema operation, so the linear scan is not on any hot path.
        private Int32 FindFirstNullRow()
        {
            if (this.nullFlags == null) { return -1; }
            Int32 rowCount = ExistingPhysicalRowCount();
            for (Int32 rowIndex = 0; rowIndex < rowCount; rowIndex++)
            {
                if (IsNull(rowIndex)) { return rowIndex; }
            }
            return -1;
        }

        // Converts a value of some other runtime type to T, so that Object-based population - Rows.Add(1, "x"), an
        // Int32 arriving for an Int64 column, a provider handing back a widened type - behaves the way callers coming
        // from System.Data.DataTable expect. A failure is reported as a clear, column-named ArgumentException rather
        // than a bare InvalidCastException from deep inside Convert (NFR-12).
        // Matches System.Data in two places Convert.ChangeType alone does not: a String is accepted for a Guid column
        // (System.Data parses it), and text is read with the current culture, which is what a System.Data table uses
        // by default (its Locale), so "1,5" or "24/11/2026" mean the same thing in both.
        // A String column also takes any other value as its text - a Guid, for one, which is not IConvertible - the way
        // System.Data's string storage does (IFormattable with the current culture, otherwise ToString).
        private T ConvertToColumnType(Object value)
        {
            Type targetType = typeof(T);
            Type actualType = value.GetType();
            try
            {
                if (targetType == typeof(Guid) && value is String guidText) { return (T)(Object)new Guid(guidText); }
                if (targetType == typeof(String) && value is not IConvertible) { return (T)(Object)ToText(value); }
                Object convertedValue = Convert.ChangeType(value, targetType, CultureInfo.CurrentCulture);
                return (T)convertedValue;
            }
            catch (Exception conversionFailure)
            {
                throw new ArgumentException($"Column '{this.ColumnName}' holds {targetType.FullName} but was given a value of type {actualType.FullName} that cannot be converted to it.", nameof(value), conversionFailure);
            }
        }

        // The text a String column stores for a value that is not IConvertible.
        private static String ToText(Object value)
        {
            if (value is IFormattable formattable) { return formattable.ToString(null, CultureInfo.CurrentCulture); }
            return value.ToString();
        }
        #endregion
    }
}
