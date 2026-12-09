import { act } from '@testing-library/react';
import { vi, type Mock } from 'vitest';
import type { RefundRequest } from '../src/api/types';

export type FetchMock = Mock<(input: string, init: RequestInit) => Promise<Response>>;

export function json(status: number, body: unknown, contentType = 'application/json'): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': contentType } });
}

export function empty(status: number): Response {
  return new Response(null, { status });
}

export function problem(status: number, extra: Record<string, unknown> = {}): Response {
  return json(status, { status, ...extra }, 'application/problem+json');
}

/** A fetch mock, also set as the global fetch so the app's default client uses it. Never touches the network. */
export function stubFetch(): FetchMock {
  const fetchMock: FetchMock = vi.fn();
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

/** Lets pending promises and timers up to `ms` run, with fake timers on. */
export async function advance(ms = 0): Promise<void> {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

export function headersOf(init: RequestInit | undefined): Record<string, string> {
  return (init?.headers ?? {}) as Record<string, string>;
}

export const APPROVER_KEY = 'sp_TEST-approver-key-not-real';
export const TICKETS_KEY = 'sp_TEST-tickets-key-not-real';

export function refundRequest(overrides: Partial<RefundRequest> = {}): RefundRequest {
  return {
    id: '0193a5b0-0000-7000-8000-000000000001',
    ticketId: '0193a5b0-0000-7000-8000-0000000000a1',
    requesterId: 'usr-1001',
    orderId: 'ord-1001',
    paymentIds: ['pay-1001', 'pay-1002'],
    amount: 450,
    approvedAmount: null,
    refundedAmount: 0,
    reservedAmount: 0,
    remainingAmount: 450,
    currency: 'USD',
    reason: 'The freelancer missed the deadline.',
    status: 'Pending',
    kind: 'refund',
    createdAt: '2026-12-01T08:00:00+00:00',
    decidedAt: null,
    decidedBy: null,
    approvedBy: [],
    requiredApprovals: 1,
    ...overrides,
  };
}
