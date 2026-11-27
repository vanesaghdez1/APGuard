import { useCallback, useEffect, useMemo, useState } from "react";
import { api, isBusy, money, ruleLabel, statusLabel, type Correction, type InvoiceDetail, type Line } from "./api";

type Fields = {
  vendorName: string;
  vendorTaxId: string;
  invoiceNumber: string;
  invoiceDate: string;
  dueDate: string;
  purchaseOrderNumber: string;
  bankAccountNumber: string;
  currency: string;
  subtotal: string;
  tax: string;
  total: string;
};

const TEXT_FIELDS: { key: keyof Fields; label: string; type?: string; placeholder?: (d: InvoiceDetail) => string }[] = [
  { key: "vendorName", label: "Vendor" },
  { key: "vendorTaxId", label: "Vendor tax id" },
  { key: "invoiceNumber", label: "Invoice number" },
  { key: "purchaseOrderNumber", label: "PO number" },
  { key: "invoiceDate", label: "Invoice date", placeholder: () => "YYYY-MM-DD" },
  { key: "dueDate", label: "Due date", placeholder: () => "YYYY-MM-DD" },
  { key: "currency", label: "Currency" },
  {
    key: "bankAccountNumber", label: "Bank account",
    placeholder: (d) => (d.bankAccountLast4 ? `ending ${d.bankAccountLast4} — type to replace` : "not on invoice"),
  },
  { key: "subtotal", label: "Subtotal", type: "number" },
  { key: "tax", label: "Tax", type: "number" },
  { key: "total", label: "Total", type: "number" },
];

const s = (v: string | number | null | undefined) => (v == null ? "" : String(v));
const amt = (v: number | null | undefined) => (v == null ? "" : v.toFixed(2));

const toFields = (d: InvoiceDetail): Fields => ({
  vendorName: s(d.vendorName),
  vendorTaxId: s(d.vendorTaxId),
  invoiceNumber: s(d.invoiceNumber),
  invoiceDate: s(d.invoiceDate),
  dueDate: s(d.dueDate),
  purchaseOrderNumber: s(d.purchaseOrderNumber),
  bankAccountNumber: "", // never sent to the browser; typing a value replaces it
  currency: s(d.currency),
  subtotal: amt(d.subtotal),
  tax: amt(d.tax),
  total: amt(d.total),
});

type EditLine = { sku: string; description: string; quantity: string; unitPrice: string; amount: string };
const toEditLines = (lines: Line[]): EditLine[] =>
  lines.map((l) => ({ sku: s(l.sku), description: l.description, quantity: s(l.quantity), unitPrice: s(l.unitPrice), amount: amt(l.amount) }));

const EDITABLE = new Set(["OnHold", "Approved", "Failed"]);

export default function Review({ id, onClose, onChanged }: { id: number; onClose: () => void; onChanged: () => void }) {
  const [d, setD] = useState<InvoiceDetail | null>(null);
  const [fields, setFields] = useState<Fields | null>(null);
  const [lines, setLines] = useState<EditLine[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [working, setWorking] = useState(false);

  const load = useCallback(async () => {
    try {
      const detail = await api.get(id);
      setD(detail);
      setFields(toFields(detail));
      setLines(toEditLines(detail.lines));
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [id]);

  useEffect(() => { load(); }, [load]);

  // Keep reading the invoice until the worker is done with it.
  useEffect(() => {
    if (!d || !isBusy(d.status)) return;
    const t = setInterval(load, 1500);
    return () => clearInterval(t);
  }, [d, load]);

  const correction = useMemo((): Correction => {
    if (!d || !fields) return {};
    const base = toFields(d);
    const c: Record<string, unknown> = {};
    for (const { key, type } of TEXT_FIELDS) {
      const v = fields[key].trim();
      if (v === base[key].trim() || v === "") continue;
      c[key] = type === "number" ? Number(v) : v;
    }
    const before = JSON.stringify(toEditLines(d.lines));
    if (JSON.stringify(lines) !== before)
      c.lines = lines.map((l) => ({
        sku: l.sku.trim() || null, description: l.description.trim(),
        quantity: Number(l.quantity) || 0, unitPrice: Number(l.unitPrice) || 0, amount: Number(l.amount) || 0,
      }));
    return c as Correction;
  }, [d, fields, lines]);

  const dirty = Object.keys(correction).length > 0;
  const invalidLines = lines.some((l) => !l.description.trim());
  const isoDate = /^\d{4}-\d{2}-\d{2}$/;
  const invalidDates = [fields?.invoiceDate, fields?.dueDate].some((v) => v && !isoDate.test(v.trim()));

  const run = async (what: () => Promise<unknown>, message?: string) => {
    setWorking(true);
    setError(null);
    try {
      await what();
      if (message) setNotice(message);
      await load();
      onChanged();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setWorking(false);
    }
  };

  if (!d || !fields)
    return (
      <div className="review">
        <button className="link" onClick={onClose}>← All invoices</button>
        {error ? <p className="error">{error}</p> : <p className="muted">Loading…</p>}
      </div>
    );

  const editable = EDITABLE.has(d.status);
  const open = d.findings.filter((f) => !f.resolved);
  const accepted = d.findings.filter((f) => f.resolved);
  const linesSum = lines.reduce((n, l) => n + (Number(l.amount) || 0), 0);

  return (
    <div className="review">
      <div className="review-head">
        <button className="link" onClick={onClose}>← All invoices</button>
        <div>
          <h2>{d.vendorName ?? d.fileName} <span className={`badge ${d.status}`}>{statusLabel[d.status]}</span></h2>
          <p className="muted">
            #{d.invoiceNumber ?? "—"} · PO {d.purchaseOrderNumber ?? "—"} · {money(d.total, d.currency)} ·{" "}
            {d.source.startsWith("email:") ? `emailed by ${d.source.slice(6)}` : "uploaded"}
            {d.externalReference && ` · exported as ${d.externalReference}`}
          </p>
        </div>
      </div>

      {error && <p className="error" role="alert">{error}</p>}
      {notice && <p className="notice" role="status">{notice}</p>}
      {d.errorMessage && <p className="error">Extraction failed: {d.errorMessage} — fill the fields by hand or reprocess.</p>}
      {isBusy(d.status) && <p className="notice">AI is reading this invoice…</p>}

      <div className="split">
        <section className="preview card" aria-label="Original document">
          {!d.hasDocument ? (
            <p className="muted">The original file is not available.</p>
          ) : d.contentType === "application/pdf" ? (
            <iframe title="Invoice document" src={api.documentUrl(d.id)} />
          ) : (
            <img alt="Invoice document" src={api.documentUrl(d.id)} />
          )}
        </section>

        <section className="side">
          <div className="card">
            <h3>Findings</h3>
            {open.length === 0 && <p className="muted">{isBusy(d.status) ? "Not checked yet." : "No open problems."}</p>}
            <ul className="findings">
              {open.map((f) => (
                <li key={f.id} className={f.severity}>
                  <strong>{ruleLabel(f.ruleCode)}</strong> {f.message}
                  {f.amountAtRisk > 0 && <span className="risk">{money(f.amountAtRisk, d.currency)} at risk</span>}
                </li>
              ))}
              {accepted.map((f) => (
                <li key={f.id} className="resolved">
                  <strong>{ruleLabel(f.ruleCode)} · accepted</strong> {f.message}
                </li>
              ))}
            </ul>

            <div className="actions">
              {d.status === "OnHold" && (
                <>
                  <button disabled={working} onClick={() => run(() => api.decide(d.id, "approve"), "Approved.")}>Approve anyway</button>
                  <button disabled={working} className="danger" onClick={() => run(() => api.decide(d.id, "reject"), "Rejected.")}>Reject</button>
                </>
              )}
              {d.status === "Approved" && (
                <>
                  <button disabled={working} className="primary" onClick={() => run(() => api.exportOne(d.id), "Exported to accounting.")}>Export</button>
                  <button disabled={working} className="danger" onClick={() => run(() => api.decide(d.id, "reject"), "Rejected.")}>Reject</button>
                </>
              )}
              {(d.status === "OnHold" || d.status === "Approved" || d.status === "Failed") && (
                <button disabled={working} onClick={() => run(() => api.reprocess(d.id), "Reading the document again…")}>Read again</button>
              )}
            </div>
          </div>

          <form className="card" onSubmit={(e) => {
            e.preventDefault();
            run(async () => {
              const r = await api.correct(d.id, correction);
              setNotice(r.changes ? `Saved ${r.changes} change(s). Checks ran again: ${statusLabel[r.status]}.` : "Nothing changed.");
            });
          }}>
            <h3>Extracted fields</h3>
            <div className="fields">
              {TEXT_FIELDS.map(({ key, label, type, placeholder }) => (
                <label key={key}>
                  <span>{label}</span>
                  <input type={type ?? "text"} step={type === "number" ? "0.01" : undefined} value={fields[key]}
                    disabled={!editable} placeholder={placeholder?.(d)}
                    autoComplete="off" onChange={(e) => setFields({ ...fields, [key]: e.target.value })} />
                </label>
              ))}
            </div>

            <h3>Lines <span className="muted small">sum {money(linesSum, d.currency)}</span></h3>
            <div className="table-wrap">
              <table className="lines">
                <thead>
                  <tr><th>SKU</th><th>Description</th><th className="num">Qty</th><th className="num">Unit price</th><th className="num">Amount</th><th /></tr>
                </thead>
                <tbody>
                  {lines.map((l, i) => (
                    <tr key={i}>
                      {(["sku", "description", "quantity", "unitPrice", "amount"] as const).map((k) => (
                        <td key={k} className={k === "description" || k === "sku" ? "" : "num"}>
                          <input aria-label={k} value={l[k]} disabled={!editable}
                            type={k === "sku" || k === "description" ? "text" : "number"} step="any"
                            onChange={(e) => setLines(lines.map((x, j) => (j === i ? { ...x, [k]: e.target.value } : x)))} />
                        </td>
                      ))}
                      <td>
                        {editable && (
                          <button type="button" className="link" aria-label="Remove line"
                            onClick={() => setLines(lines.filter((_, j) => j !== i))}>✕</button>
                        )}
                      </td>
                    </tr>
                  ))}
                  {lines.length === 0 && <tr><td colSpan={6} className="muted">No lines.</td></tr>}
                </tbody>
              </table>
            </div>

            {editable && (
              <div className="actions">
                <button type="button" onClick={() => setLines([...lines, { sku: "", description: "", quantity: "1", unitPrice: "0", amount: "0" }])}>
                  Add line
                </button>
                <button type="submit" className="primary" disabled={!dirty || invalidLines || invalidDates || working}>Save and re-check</button>
                {dirty && <button type="button" onClick={() => { setFields(toFields(d)); setLines(toEditLines(d.lines)); }}>Discard</button>}
              </div>
            )}
            {invalidLines && <p className="error small">Every line needs a description.</p>}
            {invalidDates && <p className="error small">Dates must be YYYY-MM-DD.</p>}
          </form>

          <div className="card">
            <h3>History</h3>
            <ol className="audit">
              {d.auditTrail.map((a) => (
                <li key={a.id}>
                  <time>{new Date(a.at + (a.at.endsWith("Z") ? "" : "Z")).toLocaleString("en-US", { dateStyle: "medium", timeStyle: "short" })}</time>
                  <strong>{a.action}</strong> <span className="muted">by {a.user}</span>
                  {a.detail && <div className="muted small">{a.detail}</div>}
                </li>
              ))}
            </ol>
            {d.modelUsed && (d.inputTokens ?? 0) + (d.outputTokens ?? 0) > 0 && (
              <p className="muted small">
                Read by {d.modelUsed} in {d.extractionMs?.toLocaleString("en-US")} ms · {d.inputTokens?.toLocaleString("en-US")} in /{" "}
                {d.outputTokens?.toLocaleString("en-US")} out tokens
              </p>
            )}
          </div>
        </section>
      </div>
    </div>
  );
}
