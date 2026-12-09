import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { RefundRequest } from '../../src/api/types';
import { UNKNOWN_AMOUNT } from '../../src/operator/amounts';
import { OperatorView } from '../../src/operator/OperatorView';
import { APPROVER_KEY, empty, headersOf, json, problem, refundRequest, stubFetch, type FetchMock } from '../helpers';

const REQUEST = refundRequest();
const LIST_URL = '/api/refund-requests';
const APPROVE_URL = `/api/refund-requests/${REQUEST.id}/approve`;
const REJECT_URL = `/api/refund-requests/${REQUEST.id}/reject`;
const TICKET_URL = `/api/refund-requests/${REQUEST.id}/ticket`;

let fetchMock: FetchMock;
let decisionReply: () => Response | Promise<Response>;

function route(items: RefundRequest[] = [REQUEST]) {
  fetchMock.mockImplementation(async (url, init) => {
    if (url === LIST_URL && init.method === 'GET') {
      return json(200, { items });
    }

    if ((url === APPROVE_URL || url === REJECT_URL) && init.method === 'POST') {
      return decisionReply();
    }

    if (url === TICKET_URL && init.method === 'GET') {
      return json(200, {
        ticketId: REQUEST.ticketId,
        requesterId: 'usr-1001',
        subject: 'Refund for ord-1001',
        body: 'The freelancer missed the deadline on order ord-1001, I want my money back',
        createdAt: '2026-12-01T07:55:00+00:00',
      });
    }

    throw new Error(`unexpected ${init.method} ${url}`);
  });
}

function calls(url: string) {
  return fetchMock.mock.calls.filter(([called]) => called === url);
}

async function showList(items: RefundRequest[] = [REQUEST]) {
  route(items);
  const user = userEvent.setup();
  render(<OperatorView apiKey={APPROVER_KEY} onKeyChange={vi.fn()} />);
  await user.click(screen.getByRole('button', { name: 'Refresh' }));
  const card = await screen.findByRole('listitem', { name: `Refund request ${items[0]?.id ?? ''}` });
  return { user, card };
}

beforeEach(() => {
  fetchMock = stubFetch();
  decisionReply = () => json(200, { ...REQUEST, status: 'Approved', decidedBy: 'jane.doe', decidedAt: '2026-12-03T09:30:00Z' });
});

describe('listing', () => {
  it('disables Refresh without a key', () => {
    render(<OperatorView apiKey={null} onKeyChange={vi.fn()} />);

    expect(screen.getByRole('button', { name: 'Refresh' })).toBeDisabled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('does not poll the list on its own', async () => {
    vi.useFakeTimers();
    route();
    render(<OperatorView apiKey={APPROVER_KEY} onKeyChange={vi.fn()} />);

    await vi.advanceTimersByTimeAsync(120000);

    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('lists pending requests with facts, amounts, approvals and the customer claim', async () => {
    const { card } = await showList([
      refundRequest({
        approvedAmount: 225.5,
        refundedAmount: 50,
        reservedAmount: 25,
        remainingAmount: 375,
        approvedBy: ['jane.doe'],
        requiredApprovals: 2,
        kind: 'clawback',
      }),
    ]);

    const [url, init] = fetchMock.mock.calls[0] ?? [];
    expect(url).toBe(LIST_URL);
    expect(headersOf(init)['X-Api-Key']).toBe(APPROVER_KEY);
    const view = within(card);
    expect(view.getByText('ord-1001')).toBeInTheDocument();
    expect(view.getByText('pay-1001, pay-1002')).toBeInTheDocument();
    expect(view.getByText('clawback')).toBeInTheDocument();
    expect(view.getByText('usr-1001')).toBeInTheDocument();
    expect(view.getByText('2026-12-01T08:00:00+00:00')).toBeInTheDocument();
    expect(view.getByText('450.00 USD')).toBeInTheDocument();
    expect(view.getByText('225.50 USD')).toBeInTheDocument();
    expect(view.getByText('50.00 USD')).toBeInTheDocument();
    expect(view.getByText('25.00 USD')).toBeInTheDocument();
    expect(view.getByText('375.00 USD')).toBeInTheDocument();
    expect(view.getByText('1 of 2 approvals: jane.doe')).toBeInTheDocument();
    const claim = view.getByText("Customer's claim (unchecked, model-written): check it against the ticket");
    expect(claim.closest('figure')).toHaveTextContent('The freelancer missed the deadline.');
  });

  it('shows null amounts as unknown and no approvals as 0 of n', async () => {
    const { card } = await showList([refundRequest({ refundedAmount: null, remainingAmount: null })]);

    expect(within(card).getAllByText(UNKNOWN_AMOUNT)).toHaveLength(2);
    expect(UNKNOWN_AMOUNT).toBe('unknown (marketplace not readable)');
    expect(within(card).getByText('0 of 1 approvals')).toBeInTheDocument();
    expect(within(card).getByText('none yet')).toBeInTheDocument();
  });

  it('shows an empty list', async () => {
    route([]);
    const user = userEvent.setup();
    render(<OperatorView apiKey={APPROVER_KEY} onKeyChange={vi.fn()} />);

    await user.click(screen.getByRole('button', { name: 'Refresh' }));

    expect(await screen.findByText('No pending refund requests.')).toBeInTheDocument();
  });

  it.each([
    [empty(401), 'The key was not accepted'],
    [empty(403), 'not allowed'],
    [empty(429), 'Too many requests'],
    [problem(503, { title: 'The refund requests could not be read. Try again later.' }), 'unavailable'],
    [json(200, { items: [{ id: 1 }] }), 'unexpected response'],
  ])('shows a message when the list fails (%#)', async (reply, text) => {
    fetchMock.mockResolvedValue(reply);
    const user = userEvent.setup();
    render(<OperatorView apiKey={APPROVER_KEY} onKeyChange={vi.fn()} />);

    await user.click(screen.getByRole('button', { name: 'Refresh' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(text);
  });

  it('shows the ticket text under the customer-written label', async () => {
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Show ticket' }));

    const label = await within(card).findByText('Ticket text (customer-written)');
    expect(label.closest('figure')).toHaveTextContent('Refund for ord-1001');
    expect(label.closest('figure')).toHaveTextContent('I want my money back');
    expect(headersOf(calls(TICKET_URL)[0]?.[1])['X-Api-Key']).toBe(APPROVER_KEY);
  });

  it('shows a message when the ticket cannot be read', async () => {
    const { user, card } = await showList();
    fetchMock.mockResolvedValueOnce(empty(404));

    await user.click(within(card).getByRole('button', { name: 'Show ticket' }));

    expect(await within(card).findByRole('alert')).toHaveTextContent('Not found');
  });
});

describe('deciding', () => {
  it('sends nothing until the approval is confirmed, then a bodiless approve for the full amount', async () => {
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    expect(calls(APPROVE_URL)).toHaveLength(0);

    await user.click(within(card).getByRole('button', { name: 'Confirm approve 450.00 USD' }));

    const [approve] = calls(APPROVE_URL);
    expect(approve?.[1].body).toBeUndefined();
    expect(headersOf(approve?.[1])['X-Api-Key']).toBe(APPROVER_KEY);
    expect(await within(card).findByRole('status')).toHaveTextContent('Decision recorded: Approved');
    expect(within(card).queryByRole('button', { name: 'Approve…' })).not.toBeInTheDocument();
  });

  it('sends a partial amount as typed', async () => {
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.type(within(card).getByLabelText(/Amount to approve/), '225.5');
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm approve 225.50 USD' }));

    expect(calls(APPROVE_URL)[0]?.[1].body).toBe('{"amount":225.5}');
  });

  it.each([
    [refundRequest(), '450.01', 'at most the requested 450.00 USD'],
    [refundRequest({ remainingAmount: 100 }), '100.01', 'at most the remaining 100.00 USD'],
    [refundRequest(), 'abc', 'with at most two decimal places'],
    [refundRequest(), '1.234', 'with at most two decimal places'],
    [refundRequest(), '0', 'with at most two decimal places'],
  ])('refuses an amount on the client (%#)', async (request, amount, text) => {
    const { user, card } = await showList([request]);

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.type(within(card).getByLabelText(/Amount to approve/), amount);
    await user.click(within(card).getByRole('button', { name: 'Continue' }));

    expect(within(card).getByRole('alert')).toHaveTextContent(text);
    expect(within(card).queryByRole('button', { name: /Confirm approve/ })).not.toBeInTheDocument();
    expect(calls(APPROVE_URL)).toHaveLength(0);
  });

  it('allows the remaining amount exactly', async () => {
    const { user, card } = await showList([refundRequest({ remainingAmount: 100 })]);

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.type(within(card).getByLabelText(/Amount to approve/), '100');
    await user.click(within(card).getByRole('button', { name: 'Continue' }));

    expect(within(card).getByRole('button', { name: 'Confirm approve 100.00 USD' })).toBeInTheDocument();
  });

  it('cancels an approval and a rejection without a request', async () => {
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    await user.click(within(card).getByRole('button', { name: 'Cancel' }));
    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Cancel' }));

    expect(calls(APPROVE_URL)).toHaveLength(0);
    expect(calls(REJECT_URL)).toHaveLength(0);
    expect(within(card).getByRole('button', { name: 'Approve…' })).toBeInTheDocument();
  });

  it('rejects only after confirmation', async () => {
    decisionReply = () => json(200, { ...REQUEST, status: 'Rejected', decidedBy: 'jane.doe' });
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    expect(calls(REJECT_URL)).toHaveLength(0);
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));

    const [reject] = calls(REJECT_URL);
    expect(reject?.[1].method).toBe('POST');
    expect(reject?.[1].body).toBeUndefined();
    expect(await within(card).findByRole('status')).toHaveTextContent('Decision recorded: Rejected');
  });

  it('shows "Awaiting a second, different approver" when the request stays Pending', async () => {
    decisionReply = () => json(200, { ...REQUEST, approvedBy: ['jane.doe'], requiredApprovals: 2, approvedAmount: 450 });
    const { user, card } = await showList([refundRequest({ requiredApprovals: 2 })]);

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm approve 450.00 USD' }));

    expect(await within(card).findByRole('status')).toHaveTextContent('Awaiting a second, different approver');
    expect(within(card).getByText('1 of 2 approvals: jane.doe')).toBeInTheDocument();
  });

  it('shows the 409 title and the remaining amount for amount_exceeds_remaining', async () => {
    decisionReply = () =>
      problem(409, {
        title: 'The approved amount is more than the order still has to refund.',
        code: 'amount_exceeds_remaining',
        remainingAmount: 125.5,
      });
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm approve 450.00 USD' }));

    const alert = await within(card).findByRole('alert');
    expect(alert).toHaveTextContent('The approved amount is more than the order still has to refund.');
    expect(alert).toHaveTextContent('Remaining: 125.50 USD');
  });

  it('shows the 409 title of another conflict', async () => {
    decisionReply = () => problem(409, { title: 'A second, different approver must approve this refund request.' });
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));

    expect(await within(card).findByRole('alert')).toHaveTextContent(
      'A second, different approver must approve this refund request.',
    );
  });

  it.each([
    [429, 'Too many requests with this key. Wait a minute, then try again.'],
    [401, 'The key was not accepted. Check the key and set it again.'],
    [403, 'This key is not allowed to do this. Check that it has the right role.'],
    [404, 'Not found. It may belong to another tenant or no longer exist.'],
    [503, 'The service is unavailable right now. Try again later.'],
  ])('shows a fixed message for %i', async (status, text) => {
    decisionReply = () => (status === 503 ? problem(503, { title: 'The refund request could not be decided.' }) : empty(status));
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));

    expect(await within(card).findByRole('alert')).toHaveTextContent(text);
  });

  it('shows a fixed message for a network error', async () => {
    decisionReply = () => Promise.reject(new TypeError('Failed to fetch'));
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));

    expect(await within(card).findByRole('alert')).toHaveTextContent('The Gateway could not be reached.');
  });

  it('disables the buttons while a decision is in flight, so a double-click sends once', async () => {
    let release: (response: Response) => void = () => {};
    decisionReply = () =>
      new Promise<Response>((resolve) => {
        release = resolve;
      });
    const { user, card } = await showList();

    await user.click(within(card).getByRole('button', { name: 'Approve…' }));
    await user.click(within(card).getByRole('button', { name: 'Continue' }));
    const confirm = within(card).getByRole('button', { name: 'Confirm approve 450.00 USD' });
    await user.dblClick(confirm);

    expect(calls(APPROVE_URL)).toHaveLength(1);
    expect(confirm).toBeDisabled();
    expect(within(card).getByRole('button', { name: 'Cancel' })).toBeDisabled();
    expect(within(card).getByRole('button', { name: 'Show ticket' })).toBeDisabled();

    release(json(200, { ...REQUEST, status: 'Approved', decidedBy: 'jane.doe' }));
    expect(await within(card).findByRole('status')).toHaveTextContent('Decision recorded: Approved');
    expect(calls(APPROVE_URL)).toHaveLength(1);
  });

  it('a Refresh after a decision drops the decided request', async () => {
    const { user, card } = await showList();
    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));
    await within(card).findByRole('status');

    route([]);
    await user.click(screen.getByRole('button', { name: 'Refresh' }));

    expect(await screen.findByText('No pending refund requests.')).toBeInTheDocument();
  });
});
