import { fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { UntrustedText } from '../../src/components/UntrustedText';
import { CustomerView } from '../../src/customer/CustomerView';
import { POLL_INTERVAL_MS } from '../../src/customer/TicketItem';
import { OperatorView } from '../../src/operator/OperatorView';
import { APPROVER_KEY, TICKETS_KEY, advance, json, refundRequest, stubFetch } from '../helpers';

const IMG = '<img src=x onerror="alert(1)">';
const SCRIPT = '<script>alert(2)</script>';
const PAYLOAD = `${IMG} and ${SCRIPT}`;

function expectNoInjectedElements() {
  expect(document.querySelector('img')).toBeNull();
  expect(document.querySelector('script')).toBeNull();
  expect(document.querySelector('[onerror]')).toBeNull();
}

describe('untrusted text renders as literal text', () => {
  it('UntrustedText keeps markup as text and preserves line breaks', () => {
    render(<UntrustedText label="Label" text={`${PAYLOAD}\nsecond line`} />);

    const block = screen.getByText('Label').closest('figure')?.querySelector('blockquote');
    expect(block?.textContent).toBe(`${PAYLOAD}\nsecond line`);
    expect(block?.childElementCount).toBe(0);
    expectNoInjectedElements();
  });

  it('the AI answer and the ticket subject', async () => {
    vi.useFakeTimers();
    const fetchMock = stubFetch();
    fetchMock.mockImplementation(async (url) =>
      url === '/api/tickets'
        ? json(202, { id: 't-1', status: 'Pending' })
        : json(200, { id: 't-1', status: 'Answered', answer: PAYLOAD }),
    );
    render(<CustomerView apiKey={TICKETS_KEY} onKeyChange={vi.fn()} />);

    fireEvent.change(screen.getByLabelText('Requester id'), { target: { value: 'usr-1' } });
    fireEvent.change(screen.getByLabelText('Subject'), { target: { value: SCRIPT } });
    fireEvent.change(screen.getByLabelText('Message'), { target: { value: IMG } });
    fireEvent.click(screen.getByRole('button', { name: 'Submit ticket' }));
    await advance(0);
    await advance(POLL_INTERVAL_MS);

    const answer = screen.getByText('AI answer (model-written)').closest('figure');
    expect(answer?.querySelector('blockquote')?.textContent).toBe(PAYLOAD);
    expect(screen.getByText(SCRIPT)).toBeInTheDocument();
    expectNoInjectedElements();
  });

  it('the reason, the ticket subject and body, and server titles in the operator view', async () => {
    const fetchMock = stubFetch();
    const request = refundRequest({ reason: PAYLOAD, requesterId: IMG });
    fetchMock.mockImplementation(async (url) => {
      if (url === '/api/refund-requests') {
        return json(200, { items: [request] });
      }

      if (url.endsWith('/ticket')) {
        return json(200, { ticketId: 't', requesterId: 'u', subject: SCRIPT, body: IMG, createdAt: 'c' });
      }

      return json(409, { title: PAYLOAD }, 'application/problem+json');
    });
    const user = userEvent.setup();
    render(<OperatorView apiKey={APPROVER_KEY} onKeyChange={vi.fn()} />);

    await user.click(screen.getByRole('button', { name: 'Refresh' }));
    const card = await screen.findByRole('listitem');
    await user.click(within(card).getByRole('button', { name: 'Show ticket' }));
    await within(card).findByText('Ticket text (customer-written)');
    await user.click(within(card).getByRole('button', { name: 'Reject…' }));
    await user.click(within(card).getByRole('button', { name: 'Confirm reject' }));

    expect(await within(card).findByRole('alert')).toHaveTextContent(PAYLOAD);
    const claim = within(card).getByText(/Customer's claim/).closest('figure');
    expect(claim?.querySelector('blockquote')?.textContent).toBe(PAYLOAD);
    const ticket = within(card).getByText('Ticket text (customer-written)').closest('figure');
    expect(ticket?.querySelector('blockquote')?.textContent).toBe(`${SCRIPT}\n\n${IMG}`);
    expect(within(card).getByText(IMG)).toBeInTheDocument();
    expectNoInjectedElements();
  });
});
