import type { ReactNode } from "react";
import { cn } from "./cn";

export interface Column<T> {
  key: string;
  header: string;
  align?: "end";
  hideOnSmall?: boolean;
  srOnlyHeader?: boolean;
  cell: (row: T) => ReactNode;
}

interface Props<T> {
  rows: readonly T[];
  columns: readonly Column<T>[];
  rowKey: (row: T) => string;
  label: string;
  footer?: ReactNode;
}

/**
 * On a phone each row restacks into a small labeled grid instead of scrolling sideways: the first column leads the row,
 * a column whose header is only for screen readers stays beside it, and every other cell shows its header, kept in `data-label`, as a visible label.
 * The explicit table roles keep the row and column semantics once the cells stop being laid out as a table.
 */
export function Table<T>({ rows, columns, rowKey, label, footer }: Props<T>) {
  return (
    <div className="table-wrap">
      <table className="table restack" role="table" aria-label={label}>
        <thead role="rowgroup">
          <tr role="row">
            {columns.map((c) => (
              <th key={c.key} scope="col" role="columnheader" className={cn(c.align === "end" && "is-end", c.hideOnSmall && "hide-sm")}>
                <span className={cn(c.srOnlyHeader && "sr")}>{c.header}</span>
              </th>
            ))}
          </tr>
        </thead>
        <tbody role="rowgroup">
          {rows.map((row) => (
            <tr key={rowKey(row)} role="row">
              {columns.map((c, i) => (
                <td
                  key={c.key}
                  role="cell"
                  data-label={i > 0 && !c.srOnlyHeader ? c.header : undefined}
                  className={cn(c.align === "end" && "is-end", c.hideOnSmall && "hide-sm", i === 0 && "is-lead", i > 0 && c.srOnlyHeader && "is-tool")}
                >
                  {c.cell(row)}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
      {footer && <div className="table-foot">{footer}</div>}
    </div>
  );
}
