import type { PeriodKey } from './period'

export type CategoryKind = 'expense' | 'income' | 'investment'
export type Category = { id: string; name: string; emoji: string; color: string; kind: CategoryKind }
export type CategoryWithCount = Category & { transactionCount: number }
export type Tag = { id: string; name: string; color: string }

export type Account = {
  id: string; name: string; bank: string; provider: string; currency: string
  balance: number; iban: string | null; maskedPan: string | null; color: string
  isArchived: boolean; isExcluded: boolean; connectionId: string | null
  /** Alert when the balance drops below this (account currency); null = alerts off. */
  lowBalanceThreshold: number | null
  /** Telegram chat this account alerts; null = the default chat from Settings. */
  lowBalanceChatId: string | null
  /** The cash held in this currency, where withdrawals land. There is at most one per currency. */
  isCash: boolean
}

export type Tx = {
  id: string; accountId: string; accountName: string; accountColor: string; bank: string
  amount: number; currency: string; description: string; counterParty: string | null
  mcc: number | null; category: Category | null; tags: Tag[]; occurredAt: string
  source: string; note: string | null; isExcluded: boolean; isInternal: boolean
  /**
   * On a withdrawal that was moved to a cash wallet: what the wallet received. `corrected` means
   * you said so — otherwise it is simply the bank's amount, and follows it if a hold settles.
   * The wallet's own row carries `source: 'cash'` instead, and has no `cash` of its own.
   */
  cash: { amount: number; currency: string; corrected: boolean } | null
  /**
   * What the operation was worth in another currency, when the bank said: a card payment
   * abroad, or the far side of a currency exchange between two wallets.
   */
  originalAmount: number | null
  originalCurrency: string | null
}

export type Meta = { accounts: Account[]; categories: Category[]; tags: Tag[] }
export type Paged<T> = { items: T[]; total: number; page: number; pageSize: number }

export type Dashboard = {
  /** Currency every converted number on the dashboard is reported in. */
  currency: string
  baseCurrency: string
  availableCurrencies: string[]
  netWorth: number
  accounts: { account: Account; balanceConverted: number }[]
  /**
   * The window every figure below is counted over, and the one it is measured against.
   * All four dates are inclusive, so they can be printed exactly as they were counted.
   */
  period: { key: PeriodKey; start: string; end: string; previousStart: string; previousEnd: string }
  totals: { income: number; expense: number; invested: number; net: number }
  previous: { income: number; expense: number; invested: number }
  /** Net contributions to investment categories over all time — deliberately outside the window. */
  allTimeInvested: number
  spendingByCategory: { categoryId: string | null; name: string; emoji: string; color: string; amount: number }[]
  /** The window's spending cut by the account it left from. */
  spendingByAccount: { accountId: string; name: string; bank: string; color: string; amount: number }[]
  spendingByTag: { tagId: string; name: string; color: string; amount: number }[]
  /** The window's spending carrying no tag at all. */
  untaggedSpending: number
  /** Transactions in the window wearing more than one tag — the reason tag slices can overlap. */
  multiTagCount: number
  /**
   * Per-month context around the window rather than the window itself: it always runs to the
   * current month, so the net-worth line can be walked back from today's balance.
   */
  cashflow: { month: string; income: number; expense: number; invested: number }[]
  recent: Tx[]
}

export type Connection = {
  id: string; provider: string; displayName: string; status: string
  lastSyncedAt: string | null; lastError: string | null
  accountCount: number; consentValidUntil: string | null
  /** Accounts deleted from this connection, which sync no longer recreates. */
  ignoredAccountCount: number
}

export type Rule = { id: string; pattern: string; priority: number; category: Category }

/** How far back a rule reaches over transactions that already exist. */
export type RuleScope = 'none' | 'automatic' | 'all'
/**
 * Matching transactions the rule would change, split by how much of a decision their current
 * category was. `untouched` is the ones you filed by hand — plus any filed before Skarb started
 * recording that — and they are only rewritten when you ask for them by name.
 */
export type RuleMatchCounts = { uncategorized: number; automatic: number; untouched: number }
export type RuleSuggestion = {
  /** Null means there is nothing worth offering here — don't show the sheet. */
  pattern: string | null
  alternatives: string[]
  /** Set when a rule already claims this exact keyword: repoint it rather than adding a second. */
  existingRule: { id: string; pattern: string; category: Category } | null
  matches: RuleMatchCounts
  sample: Tx[]
}
/** One rewritten transaction and what it was filed as before — everything undo needs. */
export type RuleRevert = { transactionId: string; previousCategoryId: string | null; previousSource: string | null }
export type RuleApplied = { id: string; applied: number; reverts: RuleRevert[] }
/** A bulk edit hands back what each re-filed row was before, so the toast can offer an undo. */
export type BulkResult = { updated: number; reverts: RuleRevert[] }
/** One edit over a selection. Fields left out are left alone. */
export type BulkPatch = {
  categorySet?: boolean; categoryId?: string | null
  addTagIds?: string[]; removeTagIds?: string[]
  isInternal?: boolean; isExcluded?: boolean
}
export type SyncStatus = {
  running: string[]
  logs: { at: string; provider: string; message: string; success: boolean; newTransactions: number }[]
}

export type TelegramSettings = { hasToken: boolean; botUsername: string | null }
export type TelegramChat = { id: string; name: string }

export type Session = { authenticated: boolean; email: string | null; setupRequired: boolean }
export type SetupChallenge = { secret: string; provisioningUri: string }

/** No session (or it expired). Thrown separately so the app can fall back to the sign-in screen. */
export class UnauthorizedError extends Error {
  constructor(message = 'Your session has ended. Please sign in again.') {
    super(message)
    this.name = 'UnauthorizedError'
  }
}

async function http<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    headers: { 'Content-Type': 'application/json' },
    // The session lives in an HttpOnly cookie — it has to ride along with every call.
    credentials: 'include',
    ...init,
  })
  if (!res.ok) {
    let message = `${res.status} ${res.statusText}`
    try {
      const body = await res.json()
      if (body?.error) message = body.error
    } catch { /* keep default */ }
    if (res.status === 401) throw new UnauthorizedError(message)
    throw new Error(message)
  }
  if (res.status === 204) return undefined as T
  return res.json()
}

/** Array values are repeated (`tagIds=a&tagIds=b`), which is how the API reads a set. */
function query(params: Record<string, string | string[]>) {
  const q = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (Array.isArray(value)) value.forEach((v) => q.append(key, v))
    else q.set(key, value)
  }
  return q
}

const get = <T,>(url: string) => http<T>(url)
const post = <T,>(url: string, body?: unknown) => http<T>(url, { method: 'POST', body: body === undefined ? undefined : JSON.stringify(body) })
const patch = <T,>(url: string, body: unknown) => http<T>(url, { method: 'PATCH', body: JSON.stringify(body) })
const del = (url: string) => http<void>(url, { method: 'DELETE' })

export const api = {
  session: () => get<Session>('/api/auth/session'),
  setup: (body: { setupToken: string; email: string; password: string }) =>
    post<SetupChallenge>('/api/auth/setup', body),
  setupConfirm: (body: { setupToken: string; code: string }) =>
    post<{ recoveryCodes: string[] }>('/api/auth/setup/confirm', body),
  login: (body: { email: string; password: string; code?: string; recoveryCode?: string }) =>
    post<void>('/api/auth/login', body),
  logout: () => post<void>('/api/auth/logout'),
  changePassword: (body: { currentPassword: string; newPassword: string }) =>
    post<void>('/api/auth/password', body),
  newRecoveryCodes: (body: { currentPassword: string }) =>
    post<{ recoveryCodes: string[] }>('/api/auth/recovery-codes', body),
  recoveryCodesLeft: () => get<{ remaining: number }>('/api/auth/recovery-codes/remaining'),

  meta: () => get<Meta>('/api/meta'),
  dashboard: (currency?: string, period?: PeriodKey) => {
    const q = new URLSearchParams()
    if (currency) q.set('currency', currency)
    if (period) q.set('period', period)
    const qs = q.toString()
    return get<Dashboard>('/api/dashboard' + (qs ? `?${qs}` : ''))
  },

  transactions: (params: Record<string, string | string[]>) =>
    get<Paged<Tx>>('/api/transactions?' + query(params)),
  /** Every id the same filters match, not just a page of them — what "select all" selects. */
  transactionIds: (params: Record<string, string | string[]>) =>
    get<{ ids: string[]; total: number }>('/api/transactions/ids?' + query(params)),
  bulkUpdateTransactions: (ids: string[], patch: BulkPatch) =>
    post<BulkResult>('/api/transactions/bulk', { ids, ...patch }),
  /** What a withdrawal would have paid out in another currency at today's rate; null = no rate. */
  cashEstimate: (txId: string, currency: string) =>
    get<{ amount: number | null }>(`/api/transactions/${txId}/cash-estimate?currency=${encodeURIComponent(currency)}`),
  createTransaction: (body: {
    accountId: string; amount: number; currency?: string; description: string
    categoryId: string | null; tagIds: string[]; occurredAt: string; note: string | null
  }) => post<Tx>('/api/transactions', body),
  updateTransaction: (id: string, body: {
    description?: string; amount?: number; occurredAt?: string; note?: string
    isExcluded?: boolean; isInternal?: boolean
    categorySet?: boolean; categoryId?: string | null; tagIds?: string[]
    /** Set true to apply the two cash fields; a null amount in another currency uses today's rate. */
    cashSet?: boolean; cashCurrency?: string; cashAmount?: number | null
  }) => patch<Tx>(`/api/transactions/${id}`, body),
  deleteTransaction: (id: string) => del(`/api/transactions/${id}`),

  /** A cash wallet (`isCash`) is named and filed by the server; everything else needs a name. */
  createAccount: (body: {
    name?: string; bank?: string; currency: string; balance: number; color?: string; isCash?: boolean
  }) => post<Account>('/api/accounts', body),
  updateAccount: (id: string, body: {
    name?: string; color?: string; isArchived?: boolean; isExcluded?: boolean
    /** Set true to apply the two lowBalance fields; null threshold turns the alert off. */
    lowBalanceSet?: boolean; lowBalanceThreshold?: number | null; lowBalanceChatId?: string | null
    isCash?: boolean
  }) => patch<Account>(`/api/accounts/${id}`, body),
  deleteAccount: (id: string) => del(`/api/accounts/${id}`),

  categories: () => get<CategoryWithCount[]>('/api/categories'),
  createCategory: (body: { name: string; emoji: string; color: string; kind: CategoryKind }) =>
    post<Category>('/api/categories', body),
  updateCategory: (id: string, body: { name: string; emoji: string; color: string; kind: CategoryKind }) =>
    patch<Category>(`/api/categories/${id}`, body),
  deleteCategory: (id: string) => del(`/api/categories/${id}`),
  createTag: (body: { name: string; color?: string }) => post<Tag>('/api/tags', body),
  updateTag: (id: string, body: { name?: string; color?: string }) => patch<Tag>(`/api/tags/${id}`, body),
  deleteTag: (id: string) => del(`/api/tags/${id}`),

  rules: () => get<Rule[]>('/api/rules'),
  /** Omitting `priority` lets the server sort the rule ahead of the seeded ones, which is the point. */
  createRule: (body: { pattern: string; categoryId: string; priority?: number; applyTo?: RuleScope }) =>
    post<RuleApplied>('/api/rules', body),
  updateRule: (id: string, body: { categoryId: string; pattern?: string; applyTo?: RuleScope }) =>
    patch<RuleApplied>(`/api/rules/${id}`, body),
  deleteRule: (id: string) => del(`/api/rules/${id}`),
  applyRules: () => post<{ scanned: number; categorized: number }>('/api/rules/apply'),
  revertRules: (entries: RuleRevert[]) => post<{ reverted: number }>('/api/rules/revert', { entries }),
  /** What a manual category change on this transaction could become. Omit `pattern` for the guess. */
  ruleSuggestion: (txId: string, pattern?: string) =>
    get<RuleSuggestion>(`/api/transactions/${txId}/rule-suggestion` +
      (pattern ? `?pattern=${encodeURIComponent(pattern)}` : '')),

  connections: () => get<Connection[]>('/api/connections'),
  renameConnection: (id: string, displayName: string) =>
    patch<Connection>(`/api/connections/${id}`, { displayName }),
  deleteConnection: (id: string) => del(`/api/connections/${id}`),
  restoreIgnoredAccounts: (id: string) =>
    post<{ restored: number }>(`/api/connections/${id}/ignored/restore`, {}),
  connectMonobank: (token: string) => post<{ id: string }>('/api/connections/monobank', { token }),
  setMonobankWebhook: (id: string, publicBaseUrl: string) =>
    post<{ webhookUrl: string }>(`/api/connections/${id}/monobank/webhook`, { publicBaseUrl }),
  connectEnableBanking: (body: { displayName: string; applicationId: string; privateKeyPem: string }) =>
    post<{ id: string }>('/api/connections/enablebanking', body),
  ebAspsps: (id: string, country: string) =>
    get<{ name: string; country: string; logo: string | null }[]>(
      `/api/connections/${id}/enablebanking/aspsps?country=${country}`),
  ebAuthorize: (id: string, body: { aspspName: string; aspspCountry: string; redirectUrl: string }) =>
    post<{ url: string }>(`/api/connections/${id}/enablebanking/authorize`, body),
  ebReauthorize: (id: string, redirectUrl: string) =>
    post<{ url: string }>(`/api/connections/${id}/enablebanking/reauthorize`, { redirectUrl }),
  ebComplete: (id: string, code: string) =>
    post<{ status: string }>(`/api/connections/${id}/enablebanking/complete`, { code }),

  telegramSettings: () => get<TelegramSettings>('/api/notifications/telegram'),
  saveTelegramSettings: (body: { botToken: string | null }) =>
    patch<TelegramSettings>('/api/notifications/telegram', body),
  telegramTest: (chatId: string) =>
    post<{ sentTo: string }>('/api/notifications/telegram/test', { chatId }),
  telegramChats: () => get<TelegramChat[]>('/api/notifications/telegram/chats'),

  syncAll: () => post<{ started: string[] }>('/api/sync'),
  syncOne: (id: string, full = false) => post<{ started: string[] }>(`/api/sync/${id}${full ? '?full=true' : ''}`),
  syncStatus: () => get<SyncStatus>('/api/sync/status'),

  importCsv: (body: {
    accountId: string; content: string
    dateColumn: number; amountColumn: number; descriptionColumn: number; currencyColumn: number | null
    dateFormat: string; decimalSeparator: string; delimiter: string; hasHeader: boolean; invertAmount: boolean
    /** A bank's own statement layout, read by its header; the column fields are then ignored. */
    format?: 'zen' | null
  }) => post<{ imported: number; skipped: number; errors: string[]; warnings?: string[] | null }>('/api/import/csv', body),
}

// Intl.NumberFormat construction is expensive and fmtMoney runs per row and per
// chart-tooltip render — cache formatters per currency/precision.
const formatters = new Map<string, Intl.NumberFormat>()

export function fmtMoney(amount: number, currency: string, opts?: { sign?: boolean; decimals?: number }) {
  const decimals = opts?.decimals ?? 2
  const key = `${currency}|${decimals}`
  let f = formatters.get(key)
  if (!f) {
    f = new Intl.NumberFormat('en-US', {
      style: 'currency', currency, currencyDisplay: 'narrowSymbol',
      minimumFractionDigits: decimals, maximumFractionDigits: decimals,
    })
    formatters.set(key, f)
  }
  const sign = amount < 0 ? '−' : opts?.sign ? '+' : ''
  return sign + f.format(Math.abs(amount))
}

export const accountLabel = (a: { bank: string; name: string }) => (a.bank ? `${a.bank} · ` : '') + a.name

/** Every mutation invalidates everything — the app is small and the query graph isn't worth hand-maintaining. */
export const refreshAll = (qc: import('@tanstack/react-query').QueryClient) => qc.invalidateQueries()
