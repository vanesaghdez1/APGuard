// Same origin in production (the API serves the built UI); Vite proxies /api in development.
const BASE = import.meta.env.VITE_API_URL ?? "";

export type Status = "Uploaded" | "Processing" | "OnHold" | "Approved" | "Rejected" | "Exported" | "Failed";

export type InvoiceRow = {
  id: number;
  fileName: string;
  status: Status;
  vendorName: string | null;
  invoiceNumber: string | null;
  total: number | null;
  currency: string | null;
  uploadedAt: string;
  findings: number;
  amountAtRisk: number;
};

export type Finding = {
  id: number;
  ruleCode: string;
  severity: "Info" | "Warning" | "Critical";
  message: string;
  amountAtRisk: number;
  resolved: boolean;
};

export type Line = { id?: number; sku: string | null; description: string; quantity: number; unitPrice: number; amount: number };

export type InvoiceDetail = {
  id: number;
  fileName: string;
  contentType: string;
  status: Status;
  source: string;
  uploadedAt: string;
  processedAt: string | null;
  errorMessage: string | null;
  hasDocument: boolean;
  vendorName: string | null;
  vendorTaxId: string | null;
  vendorId: number | null;
  invoiceNumber: string | null;
  invoiceDate: string | null;
  dueDate: string | null;
  purchaseOrderNumber: string | null;
  bankAccountLast4: string | null;
  currency: string | null;
  subtotal: number | null;
  tax: number | null;
  total: number | null;
  modelUsed: string | null;
  inputTokens: number | null;
  outputTokens: number | null;
  extractionMs: number | null;
  exportedAt: string | null;
  externalReference: string | null;
  amountAtRisk: number;
  lines: Line[];
  findings: Finding[];
  auditTrail: { id: number; action: string; detail: string | null; user: string; at: string }[];
};

export type Correction = Partial<{
  vendorName: string;
  vendorTaxId: string;
  invoiceNumber: string;
  invoiceDate: string;
  dueDate: string;
  purchaseOrderNumber: string;
  bankAccountNumber: string;
  currency: string;
  subtotal: number;
  tax: number;
  total: number;
  lines: Line[];
}>;

export type Dashboard = {
  byStatus: { status: Status; count: number }[];
  byRule: { rule: string; count: number; amountAtRisk: number }[];
  totalAtRisk: number;
  extraction: { processed: number; avgExtractionMs: number | null; inputTokens: number | null; outputTokens: number | null } | null;
};

let reviewer = "";
export const setReviewer = (name: string) => (reviewer = name.trim());

async function call<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers = new Headers(init.headers);
  // Header values must be ASCII; names like "Méndez" are percent-encoded and decoded by the API.
  if (reviewer) headers.set("X-User", encodeURIComponent(reviewer));
  const res = await fetch(`${BASE}${path}`, { ...init, headers });
  if (!res.ok) {
    let msg = await res.text();
    try {
      const j = JSON.parse(msg);
      msg = j.detail ?? j.title ?? msg;
    } catch {
      /* plain text */
    }
    throw new Error(msg.replace(/^"|"$/g, "") || `${res.status} ${res.statusText}`);
  }
  const text = await res.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

const json = (body: unknown): RequestInit => ({
  method: "PUT",
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify(body),
});

export const api = {
  list: (status?: Status | "", search?: string) => {
    const q = new URLSearchParams();
    if (status) q.set("status", status);
    if (search) q.set("search", search);
    return call<InvoiceRow[]>(`/api/invoices${q.size ? `?${q}` : ""}`);
  },
  get: (id: number) => call<InvoiceDetail>(`/api/invoices/${id}`),
  documentUrl: (id: number) => `${BASE}/api/invoices/${id}/document`,
  upload: (files: File[]) => {
    const form = new FormData();
    files.forEach((f) => form.append("files", f));
    return call<{ ids: number[] }>("/api/invoices", { method: "POST", body: form });
  },
  correct: (id: number, c: Correction) => call<{ status: Status; changes: number }>(`/api/invoices/${id}`, json(c)),
  decide: (id: number, decision: "approve" | "reject") => call(`/api/invoices/${id}/${decision}`, { method: "POST" }),
  reprocess: (id: number) => call(`/api/invoices/${id}/reprocess`, { method: "POST" }),
  exportOne: (id: number) => call<{ reference: string }>(`/api/invoices/${id}/export`, { method: "POST" }),
  exportApproved: () =>
    call<{ exported: number; failed: number; results: { id: number; ok: boolean; error: string | null }[] }>(
      "/api/invoices/export",
      { method: "POST" },
    ),
  dashboard: () => call<Dashboard>("/api/dashboard"),
};

export const isBusy = (s: Status) => s === "Uploaded" || s === "Processing";

/** Currency comes from AI extraction and may not be a valid ISO code; never let formatting crash the page. */
export const money = (n: number | null | undefined, cur?: string | null) => {
  if (n == null) return "—";
  try {
    return n.toLocaleString("en-US", { style: "currency", currency: cur || "USD" });
  } catch {
    return `${n.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 })} ${cur}`;
  }
};

export const statusLabel: Record<Status, string> = {
  Uploaded: "Queued",
  Processing: "Reading",
  OnHold: "On hold",
  Approved: "Approved",
  Rejected: "Rejected",
  Exported: "Exported",
  Failed: "Failed",
};

const RULE_LABELS: Record<string, string> = {
  DUPLICATE: "Duplicate invoice",
  PRICE_OVER_PO: "Price above PO",
  QTY_OVER_RECEIVED: "Billed more than received",
  BANK_ACCOUNT_CHANGED: "Bank account changed",
  TOTALS_MISMATCH: "Totals don't add up",
  UNKNOWN_VENDOR: "Unknown vendor",
  NO_PURCHASE_ORDER: "Missing purchase order",
  LINE_NOT_ON_PO: "Charge not on PO",
  CURRENCY_MISMATCH: "Currency differs from PO",
};
export const ruleLabel = (code: string) => RULE_LABELS[code] ?? code;
