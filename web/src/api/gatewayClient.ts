import {
  isRefundRequest,
  isRefundRequestList,
  isRefundTicket,
  isSubmitTicketResponse,
  isTicketResponse,
  type RefundRequest,
  type RefundRequestList,
  type RefundTicket,
  type SubmitTicketResponse,
  type TicketResponse,
} from './types';

// The only module that calls fetch. Every call goes to a relative, same-origin /api/... URL (the dev and preview
// servers proxy it to the Gateway) and sends the API key only in the X-Api-Key header: never in a URL, a body or a log.

export const API_BASE = '/api';
export const REQUEST_TIMEOUT_MS = 15000;

/** A decimal amount with at most two decimal places, as the approver typed it. */
export const AMOUNT_PATTERN = /^\d+(\.\d{1,2})?$/;

export type FetchFn = (input: string, init: RequestInit) => Promise<Response>;

export type ApiError =
  | { kind: 'unauthorized' }
  | { kind: 'forbidden' }
  | { kind: 'notFound' }
  | { kind: 'tooLarge' }
  | { kind: 'rateLimited' }
  | { kind: 'unavailable' }
  | { kind: 'validation'; title: string | null; errors: Record<string, string[]> }
  | { kind: 'conflict'; title: string | null; code?: string; remainingAmount?: number }
  | { kind: 'timeout' }
  | { kind: 'network' }
  | { kind: 'invalidResponse' };

export type ApiResult<T> = { ok: true; data: T } | { ok: false; error: ApiError };

export interface NewTicket {
  subject: string;
  body: string;
  requesterId: string;
}

export interface GatewayClient {
  submitTicket(apiKey: string, ticket: NewTicket): Promise<ApiResult<SubmitTicketResponse>>;
  getTicket(apiKey: string, id: string): Promise<ApiResult<TicketResponse>>;
  listRefundRequests(apiKey: string): Promise<ApiResult<RefundRequestList>>;
  getRefundTicket(apiKey: string, id: string): Promise<ApiResult<RefundTicket>>;
  approveRefund(apiKey: string, id: string, amount?: string): Promise<ApiResult<RefundRequest>>;
  rejectRefund(apiKey: string, id: string): Promise<ApiResult<RefundRequest>>;
}

/** True when the text is a valid amount to approve: the decimal format and more than zero. */
export function isValidAmount(amount: string): boolean {
  return AMOUNT_PATTERN.test(amount) && /[1-9]/.test(amount);
}

/**
 * The JSON number for a validated amount, built from the string as written so a float never rounds it. Leading zeros
 * are dropped, because JSON numbers may not have them ("007.50" becomes 7.50).
 */
function amountJson(amount: string): string {
  return amount.replace(/^0+(?=\d)/, '');
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

async function readJson(response: Response): Promise<unknown> {
  try {
    return await response.json();
  } catch {
    return undefined;
  }
}

function problemTitle(problem: unknown): string | null {
  return isObject(problem) && typeof problem.title === 'string' ? problem.title : null;
}

function fieldErrors(problem: unknown): Record<string, string[]> {
  const errors: Record<string, string[]> = {};
  if (isObject(problem) && isObject(problem.errors)) {
    for (const [field, messages] of Object.entries(problem.errors)) {
      if (Array.isArray(messages)) {
        const texts = messages.filter((message): message is string => typeof message === 'string');
        if (texts.length > 0) {
          errors[field] = texts;
        }
      }
    }
  }

  return errors;
}

async function errorFor(response: Response): Promise<ApiError> {
  switch (response.status) {
    case 400: {
      const problem = await readJson(response);
      return { kind: 'validation', title: problemTitle(problem), errors: fieldErrors(problem) };
    }
    case 401:
      return { kind: 'unauthorized' };
    case 403:
      return { kind: 'forbidden' };
    case 404:
      return { kind: 'notFound' };
    case 409: {
      const problem = await readJson(response);
      const error: ApiError & { kind: 'conflict' } = { kind: 'conflict', title: problemTitle(problem) };
      if (isObject(problem)) {
        if (typeof problem.code === 'string') {
          error.code = problem.code;
        }

        if (typeof problem.remainingAmount === 'number' && Number.isFinite(problem.remainingAmount)) {
          error.remainingAmount = problem.remainingAmount;
        }
      }

      return error;
    }
    case 413:
      return { kind: 'tooLarge' };
    case 429:
      return { kind: 'rateLimited' };
    default:
      return response.status >= 500 ? { kind: 'unavailable' } : { kind: 'invalidResponse' };
  }
}

export function createGatewayClient(fetchFn: FetchFn = (input, init) => globalThis.fetch(input, init)): GatewayClient {
  async function send<T>(
    apiKey: string,
    method: 'GET' | 'POST',
    path: string,
    isData: (value: unknown) => value is T,
    jsonBody?: string,
  ): Promise<ApiResult<T>> {
    const headers: Record<string, string> = { Accept: 'application/json', 'X-Api-Key': apiKey };
    if (jsonBody !== undefined) {
      headers['Content-Type'] = 'application/json';
    }

    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
    try {
      let response: Response;
      try {
        response = await fetchFn(`${API_BASE}${path}`, {
          method,
          headers,
          body: jsonBody,
          signal: controller.signal,
          credentials: 'omit',
          cache: 'no-store',
        });
      } catch {
        return { ok: false, error: controller.signal.aborted ? { kind: 'timeout' } : { kind: 'network' } };
      }

      if (!response.ok) {
        return { ok: false, error: await errorFor(response) };
      }

      const data = await readJson(response);
      if (controller.signal.aborted) {
        return { ok: false, error: { kind: 'timeout' } };
      }

      return isData(data) ? { ok: true, data } : { ok: false, error: { kind: 'invalidResponse' } };
    } finally {
      clearTimeout(timer);
    }
  }

  const id = (value: string) => encodeURIComponent(value);

  return {
    submitTicket: (apiKey, ticket) =>
      send(
        apiKey,
        'POST',
        '/tickets',
        isSubmitTicketResponse,
        JSON.stringify({ subject: ticket.subject, body: ticket.body, requesterId: ticket.requesterId }),
      ),
    getTicket: (apiKey, ticketId) => send(apiKey, 'GET', `/tickets/${id(ticketId)}`, isTicketResponse),
    listRefundRequests: (apiKey) => send(apiKey, 'GET', '/refund-requests', isRefundRequestList),
    getRefundTicket: (apiKey, requestId) =>
      send(apiKey, 'GET', `/refund-requests/${id(requestId)}/ticket`, isRefundTicket),
    approveRefund: (apiKey, requestId, amount) => {
      if (amount === undefined) {
        return send(apiKey, 'POST', `/refund-requests/${id(requestId)}/approve`, isRefundRequest);
      }

      if (!isValidAmount(amount)) {
        throw new RangeError('The amount must be a number above zero with at most two decimal places.');
      }

      return send(
        apiKey,
        'POST',
        `/refund-requests/${id(requestId)}/approve`,
        isRefundRequest,
        `{"amount":${amountJson(amount)}}`,
      );
    },
    rejectRefund: (apiKey, requestId) =>
      send(apiKey, 'POST', `/refund-requests/${id(requestId)}/reject`, isRefundRequest),
  };
}

const defaultClient = createGatewayClient();

export const { submitTicket, getTicket, listRefundRequests, getRefundTicket, approveRefund, rejectRefund } =
  defaultClient;

export { defaultClient as gatewayClient };
