import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  API_BASE,
  REQUEST_TIMEOUT_MS,
  createGatewayClient,
  type ApiResult,
  type GatewayClient,
} from '../../src/api/gatewayClient';
import { APPROVER_KEY, empty, headersOf, json, problem, refundRequest, type FetchMock } from '../helpers';

const KEY = APPROVER_KEY;
const ID = '0193a5b0-0000-7000-8000-000000000001';

function setup(): { fetchMock: FetchMock; client: GatewayClient } {
  const fetchMock: FetchMock = vi.fn();
  return { fetchMock, client: createGatewayClient(fetchMock) };
}

function lastCall(fetchMock: FetchMock): { url: string; init: RequestInit } {
  const call = fetchMock.mock.calls.at(-1);
  if (call === undefined) {
    throw new Error('fetch was not called');
  }

  return { url: call[0], init: call[1] };
}

function errorKind<T>(result: ApiResult<T>): string {
  return result.ok ? 'ok' : result.error.kind;
}

afterEach(() => {
  vi.useRealTimers();
});

describe('request shape', () => {
  it('uses the relative /api base', () => {
    expect(API_BASE).toBe('/api');
    expect(REQUEST_TIMEOUT_MS).toBe(15000);
  });

  it('submitTicket posts JSON to /api/tickets with the key only in X-Api-Key', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(202, { id: 't-1', status: 'Pending' }));

    const result = await client.submitTicket(KEY, { subject: 'S', body: 'B', requesterId: 'usr-1' });

    expect(result).toEqual({ ok: true, data: { id: 't-1', status: 'Pending' } });
    const { url, init } = lastCall(fetchMock);
    expect(url).toBe('/api/tickets');
    expect(init.method).toBe('POST');
    expect(headersOf(init)['X-Api-Key']).toBe(KEY);
    expect(headersOf(init)['Content-Type']).toBe('application/json');
    expect(JSON.parse(init.body as string)).toEqual({ subject: 'S', body: 'B', requesterId: 'usr-1' });
    expect(url).not.toContain(KEY);
    expect(init.body).not.toContain(KEY);
    expect(init.credentials).toBe('omit');
  });

  it.each([
    ['getTicket', (c: GatewayClient) => c.getTicket(KEY, ID), `/api/tickets/${ID}`],
    ['listRefundRequests', (c: GatewayClient) => c.listRefundRequests(KEY), '/api/refund-requests'],
    ['getRefundTicket', (c: GatewayClient) => c.getRefundTicket(KEY, ID), `/api/refund-requests/${ID}/ticket`],
  ])('%s sends a bodiless GET to the relative URL', async (_name, call, expectedUrl) => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(empty(404));

    await call(client);

    const { url, init } = lastCall(fetchMock);
    expect(url).toBe(expectedUrl);
    expect(init.method).toBe('GET');
    expect(init.body).toBeUndefined();
    expect(headersOf(init)['X-Api-Key']).toBe(KEY);
    expect(headersOf(init)['Content-Type']).toBeUndefined();
  });

  it('rejectRefund posts without a body', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(200, refundRequest({ status: 'Rejected' })));

    const result = await client.rejectRefund(KEY, ID);

    expect(errorKind(result)).toBe('ok');
    const { url, init } = lastCall(fetchMock);
    expect(url).toBe(`/api/refund-requests/${ID}/reject`);
    expect(init.method).toBe('POST');
    expect(init.body).toBeUndefined();
    expect(headersOf(init)['X-Api-Key']).toBe(KEY);
  });

  it('approveRefund without an amount posts without a body', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(200, refundRequest({ status: 'Approved' })));

    await client.approveRefund(KEY, ID);

    const { url, init } = lastCall(fetchMock);
    expect(url).toBe(`/api/refund-requests/${ID}/approve`);
    expect(init.method).toBe('POST');
    expect(init.body).toBeUndefined();
    expect(headersOf(init)['Content-Type']).toBeUndefined();
  });

  it.each([
    ['225.5', '{"amount":225.5}'],
    ['225.50', '{"amount":225.50}'],
    ['225', '{"amount":225}'],
    ['0.01', '{"amount":0.01}'],
    ['007.10', '{"amount":7.10}'],
    ['12345678901.99', '{"amount":12345678901.99}'],
  ])('approveRefund with %s sends the raw decimal %s', async (amount, body) => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(200, refundRequest()));

    await client.approveRefund(KEY, ID, amount);

    const { init } = lastCall(fetchMock);
    expect(init.body).toBe(body);
    expect(headersOf(init)['Content-Type']).toBe('application/json');
  });

  it.each(['0', '0.00', '-1', '1.234', 'abc', '', ' 1', '1e3', '1,50', '.5', 'NaN'])(
    'approveRefund with the invalid amount "%s" throws before any fetch',
    (amount) => {
      const { fetchMock, client } = setup();

      expect(() => client.approveRefund(KEY, ID, amount)).toThrow(RangeError);
      expect(fetchMock).not.toHaveBeenCalled();
    },
  );

  it('encodes the id in the path', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(empty(404));

    await client.getRefundTicket(KEY, '../tickets?x=1');

    expect(lastCall(fetchMock).url).toBe('/api/refund-requests/..%2Ftickets%3Fx%3D1/ticket');
  });

  it('uses the global fetch by default', async () => {
    const fetchMock: FetchMock = vi.fn().mockResolvedValue(json(200, { items: [] }));
    vi.stubGlobal('fetch', fetchMock);

    const result = await createGatewayClient().listRefundRequests(KEY);

    expect(result).toEqual({ ok: true, data: { items: [] } });
    expect(fetchMock).toHaveBeenCalledOnce();
  });
});

describe('status mapping', () => {
  it('maps 400 to validation with field errors', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(
      problem(400, {
        title: 'One or more validation errors occurred.',
        errors: { subject: ['The subject field is required.'], body: ['Too long.', 7] },
      }),
    );

    const result = await client.submitTicket(KEY, { subject: '', body: 'x', requesterId: 'u' });

    expect(result).toEqual({
      ok: false,
      error: {
        kind: 'validation',
        title: 'One or more validation errors occurred.',
        errors: { subject: ['The subject field is required.'], body: ['Too long.'] },
      },
    });
  });

  it('maps a 400 without a problem body to validation without errors', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(empty(400));

    const result = await client.approveRefund(KEY, ID, '1');

    expect(result).toEqual({ ok: false, error: { kind: 'validation', title: null, errors: {} } });
  });

  it('maps 409 with code and remainingAmount', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(
      problem(409, { title: 'Too much.', code: 'amount_exceeds_remaining', remainingAmount: 125.5 }),
    );

    const result = await client.approveRefund(KEY, ID, '200');

    expect(result).toEqual({
      ok: false,
      error: { kind: 'conflict', title: 'Too much.', code: 'amount_exceeds_remaining', remainingAmount: 125.5 },
    });
  });

  it('maps 409 without a code', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(problem(409, { title: 'The refund request has already been decided.' }));

    const result = await client.rejectRefund(KEY, ID);

    expect(result).toEqual({
      ok: false,
      error: { kind: 'conflict', title: 'The refund request has already been decided.' },
    });
  });

  it.each([
    [401, 'unauthorized'],
    [403, 'forbidden'],
    [404, 'notFound'],
    [413, 'tooLarge'],
    [429, 'rateLimited'],
    [500, 'unavailable'],
    [502, 'unavailable'],
    [503, 'unavailable'],
    [415, 'invalidResponse'],
  ])('maps %i to %s', async (status, kind) => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(status === 503 ? problem(503, { title: 'Try again later.' }) : empty(status));

    const result = await client.listRefundRequests(KEY);

    expect(result).toEqual({ ok: false, error: { kind } });
  });

  it('maps a rejected fetch to network', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockRejectedValue(new TypeError('Failed to fetch'));

    expect(errorKind(await client.getTicket(KEY, ID))).toBe('network');
  });

  it('aborts after REQUEST_TIMEOUT_MS and maps it to timeout', async () => {
    vi.useFakeTimers();
    const { fetchMock, client } = setup();
    fetchMock.mockImplementation(
      (_url, init) =>
        new Promise<Response>((_resolve, reject) => {
          init.signal?.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')));
        }),
    );

    const pending = client.listRefundRequests(KEY);
    let settled = false;
    void pending.then(() => {
      settled = true;
    });
    await vi.advanceTimersByTimeAsync(REQUEST_TIMEOUT_MS - 1);
    expect(settled).toBe(false);
    await vi.advanceTimersByTimeAsync(1);

    expect(await pending).toEqual({ ok: false, error: { kind: 'timeout' } });
    expect(vi.getTimerCount()).toBe(0);
  });

  it('clears its timeout timer after a response', async () => {
    vi.useFakeTimers();
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(200, { items: [] }));

    await client.listRefundRequests(KEY);

    expect(vi.getTimerCount()).toBe(0);
  });

  it.each([
    ['a non-JSON body', new Response('<html>oops</html>', { status: 200 })],
    ['an empty body', new Response(null, { status: 200 })],
    ['a missing field', json(200, { items: [{ ...refundRequest(), amount: undefined }] })],
    ['a wrong type', json(200, { items: [{ ...refundRequest(), amount: '450.00' }] })],
    ['no items array', json(200, { items: null })],
    ['an array root', json(200, [])],
  ])('maps a 200 with %s to invalidResponse', async (_name, response) => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(response);

    expect(errorKind(await client.listRefundRequests(KEY))).toBe('invalidResponse');
  });

  it('maps a ticket with a wrong answer type to invalidResponse', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(json(200, { id: ID, status: 'Answered', answer: 42 }));

    expect(errorKind(await client.getTicket(KEY, ID))).toBe('invalidResponse');
  });

  it('accepts a refund ticket with all fields', async () => {
    const { fetchMock, client } = setup();
    const ticket = { ticketId: ID, requesterId: 'u', subject: 's', body: 'b', createdAt: '2026-12-01T08:00:00Z' };
    fetchMock.mockResolvedValue(json(200, ticket));

    expect(await client.getRefundTicket(KEY, ID)).toEqual({ ok: true, data: ticket });
  });

  it('never puts the key or the raw response text in an error', async () => {
    const { fetchMock, client } = setup();
    fetchMock.mockResolvedValue(new Response(`secret-body ${KEY}`, { status: 500 }));

    const result = await client.listRefundRequests(KEY);

    expect(JSON.stringify(result)).not.toContain(KEY);
    expect(JSON.stringify(result)).not.toContain('secret-body');
  });
});
