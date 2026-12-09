import { fireEvent, render, screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { CustomerView } from '../../src/customer/CustomerView';
import { POLL_DEADLINE_MS, POLL_INTERVAL_MS } from '../../src/customer/TicketItem';
import { TICKETS_KEY, advance, empty, headersOf, json, problem, stubFetch, type FetchMock } from '../helpers';

const TICKET_ID = '0193a5b0-0000-7000-8000-0000000000a1';
const TICKET_URL = `/api/tickets/${TICKET_ID}`;
const ANSWER = 'Your refund request waits for human approval.';

type Reply = Response | Error;

let fetchMock: FetchMock;
let ticketReplies: Reply[];

/** Routes the fake fetch: a 202 for the submit, then the queued replies for each poll (the last one repeats). */
function routeFetch(submitReply: () => Response = () => json(202, { id: TICKET_ID, status: 'Pending' })) {
  fetchMock.mockImplementation(async (url, init) => {
    if (url === '/api/tickets' && init.method === 'POST') {
      return submitReply();
    }

    if (url === TICKET_URL && init.method === 'GET') {
      const reply = ticketReplies.length > 1 ? ticketReplies.shift() : ticketReplies[0];
      if (reply === undefined) {
        throw new Error('no reply queued');
      }

      if (reply instanceof Error) {
        throw reply;
      }

      return reply.clone();
    }

    throw new Error(`unexpected ${init.method} ${url}`);
  });
}

const pending = () => json(200, { id: TICKET_ID, status: 'Pending', answer: null });
const answered = (answer = ANSWER) => json(200, { id: TICKET_ID, status: 'Answered', answer });

function pollCount(): number {
  return fetchMock.mock.calls.filter(([url]) => url === TICKET_URL).length;
}

function renderView(apiKey: string | null = TICKETS_KEY) {
  return render(<CustomerView apiKey={apiKey} onKeyChange={vi.fn()} />);
}

function fill(values: { requesterId?: string; subject?: string; body?: string }) {
  const fields = {
    requesterId: screen.getByLabelText('Requester id'),
    subject: screen.getByLabelText('Subject'),
    body: screen.getByLabelText('Message'),
  };
  for (const [name, value] of Object.entries(values)) {
    fireEvent.change(fields[name as keyof typeof fields], { target: { value } });
  }
}

async function submitValidTicket() {
  fill({
    requesterId: 'usr-1001',
    subject: 'Refund for ord-1001',
    body: 'The freelancer missed the deadline on order ord-1001, I want my money back',
  });
  fireEvent.click(screen.getByRole('button', { name: 'Submit ticket' }));
  await advance(0);
}

function ticketItem(): HTMLElement {
  const item = screen.getByText(`Ticket ${TICKET_ID}`).closest('li');
  if (item === null) {
    throw new Error('ticket not listed');
  }

  return item;
}

beforeEach(() => {
  vi.useFakeTimers();
  fetchMock = stubFetch();
  ticketReplies = [pending()];
  routeFetch();
});

describe('submitting', () => {
  it('submits a valid ticket, lists it as Pending, then shows the answer and stops polling', async () => {
    ticketReplies = [pending(), answered()];
    renderView();

    await submitValidTicket();

    const submit = fetchMock.mock.calls[0];
    expect(submit?.[0]).toBe('/api/tickets');
    expect(headersOf(submit?.[1])['X-Api-Key']).toBe(TICKETS_KEY);
    expect(JSON.parse(submit?.[1].body as string)).toEqual({
      requesterId: 'usr-1001',
      subject: 'Refund for ord-1001',
      body: 'The freelancer missed the deadline on order ord-1001, I want my money back',
    });
    expect(within(ticketItem()).getByText('Refund for ord-1001')).toBeInTheDocument();
    expect(within(ticketItem()).getByText('Status: Pending')).toBeInTheDocument();
    expect(pollCount()).toBe(0);

    await advance(POLL_INTERVAL_MS);
    expect(pollCount()).toBe(1);
    expect(within(ticketItem()).getByText('Status: Pending')).toBeInTheDocument();

    await advance(POLL_INTERVAL_MS);
    expect(pollCount()).toBe(2);
    expect(within(ticketItem()).getByText('Status: Answered')).toBeInTheDocument();
    expect(within(ticketItem()).getByText('AI answer (model-written)')).toBeInTheDocument();
    expect(within(ticketItem()).getByText(ANSWER)).toBeInTheDocument();

    await advance(POLL_INTERVAL_MS * 10);
    expect(pollCount()).toBe(2);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('lists the newest ticket first', async () => {
    let next = 0;
    routeFetch(() => json(202, { id: `t-${++next}`, status: 'Pending' }));
    renderView();

    await submitValidTicket();
    fill({ subject: 'Second ticket', body: 'More text' });
    fireEvent.click(screen.getByRole('button', { name: 'Submit ticket' }));
    await advance(0);

    const items = screen.getAllByText(/^Ticket t-/).map((element) => element.textContent);
    expect(items).toEqual(['Ticket t-2', 'Ticket t-1']);
  });

  it('disables submit without a key', () => {
    renderView(null);

    expect(screen.getByRole('button', { name: 'Submit ticket' })).toBeDisabled();
    expect(screen.getByText('Set the Tickets key to submit a ticket.')).toBeInTheDocument();
    fill({ requesterId: 'usr-1001', subject: 'S', body: 'B' });
    fireEvent.submit(screen.getByRole('button', { name: 'Submit ticket' }).closest('form') as HTMLFormElement);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it.each([
    [{ requesterId: '', subject: '', body: '   ' }, ['The requesterId field is required.', 'The subject field is required.', 'The body field is required.']],
    [{ requesterId: 'bad id!', subject: 'S', body: 'B' }, ['The requesterId field may contain only letters, digits and . _ @ : -']],
    [{ requesterId: 'u'.repeat(101), subject: 'S', body: 'B' }, ['The requesterId field must be at most 100 characters.']],
    [{ requesterId: 'usr-1', subject: 's'.repeat(201), body: 'B' }, ['The subject field must be at most 200 characters.']],
    [{ requesterId: 'usr-1', subject: 'S', body: 'b'.repeat(10001) }, ['The body field must be at most 10000 characters.']],
  ])('shows field errors for %o without a fetch', async (values, messages) => {
    renderView();

    fill(values);
    fireEvent.click(screen.getByRole('button', { name: 'Submit ticket' }));
    await advance(0);

    for (const message of messages) {
      expect(screen.getByText(message)).toBeInTheDocument();
    }

    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('accepts the longest valid fields', async () => {
    renderView();

    fill({ requesterId: 'u'.repeat(100), subject: 's'.repeat(200), body: 'b'.repeat(10000) });
    fireEvent.click(screen.getByRole('button', { name: 'Submit ticket' }));
    await advance(0);

    expect(fetchMock).toHaveBeenCalledOnce();
  });

  it('shows the server 400 field errors', async () => {
    routeFetch(() =>
      problem(400, {
        title: 'One or more validation errors occurred.',
        errors: { subject: ['The subject field must not contain NUL characters.'], requesterId: ['Server says no.'] },
      }),
    );
    renderView();

    await submitValidTicket();

    expect(screen.getByText('The subject field must not contain NUL characters.')).toBeInTheDocument();
    expect(screen.getByText('Server says no.')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('One or more validation errors occurred.');
    expect(screen.getByText('No tickets submitted yet.')).toBeInTheDocument();
  });

  it.each([
    [() => empty(401), 'The key was not accepted'],
    [() => empty(403), 'not allowed'],
    [() => empty(413), 'too large'],
    [() => empty(429), 'Too many requests'],
    [() => problem(503, { title: 'Unavailable' }), 'unavailable'],
  ])('shows a message when the submit fails (%#)', async (reply, text) => {
    routeFetch(reply);
    renderView();

    await submitValidTicket();

    expect(screen.getByRole('alert')).toHaveTextContent(text);
    expect(screen.getByText('No tickets submitted yet.')).toBeInTheDocument();
  });
});

describe('polling', () => {
  it('retries through 503 and network errors until the answer arrives', async () => {
    ticketReplies = [problem(503, { title: 'Down' }), new TypeError('Failed to fetch'), pending(), answered()];
    renderView();
    await submitValidTicket();

    await advance(POLL_INTERVAL_MS);
    expect(within(ticketItem()).getByText(/unavailable.*Retrying/)).toBeInTheDocument();
    await advance(POLL_INTERVAL_MS);
    expect(within(ticketItem()).getByText(/could not be reached.*Retrying/)).toBeInTheDocument();
    await advance(POLL_INTERVAL_MS);
    expect(within(ticketItem()).queryByText(/Retrying/)).not.toBeInTheDocument();
    await advance(POLL_INTERVAL_MS);

    expect(pollCount()).toBe(4);
    expect(within(ticketItem()).getByText(ANSWER)).toBeInTheDocument();
  });

  it.each([
    [401, 'The key was not accepted'],
    [403, 'not allowed'],
    [404, 'Not found'],
  ])('stops polling with a message on %i', async (status, text) => {
    ticketReplies = [empty(status)];
    renderView();
    await submitValidTicket();

    await advance(POLL_INTERVAL_MS);
    expect(within(ticketItem()).getByRole('alert')).toHaveTextContent(text);

    await advance(POLL_INTERVAL_MS * 10);
    expect(pollCount()).toBe(1);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('gives up at the deadline and "Check again" restarts polling', async () => {
    renderView();
    await submitValidTicket();

    await advance(POLL_DEADLINE_MS - POLL_INTERVAL_MS);
    expect(screen.queryByText(/Still waiting for an answer/)).not.toBeInTheDocument();
    await advance(POLL_INTERVAL_MS);
    expect(screen.getByText(/Still waiting for an answer/)).toBeInTheDocument();
    const polls = pollCount();
    expect(polls).toBe(POLL_DEADLINE_MS / POLL_INTERVAL_MS);

    await advance(POLL_DEADLINE_MS);
    expect(pollCount()).toBe(polls);
    expect(vi.getTimerCount()).toBe(0);

    ticketReplies = [answered()];
    fireEvent.click(screen.getByRole('button', { name: 'Check again' }));
    await advance(POLL_INTERVAL_MS);

    expect(pollCount()).toBe(polls + 1);
    expect(screen.queryByText(/Still waiting for an answer/)).not.toBeInTheDocument();
    expect(within(ticketItem()).getByText(ANSWER)).toBeInTheDocument();
  });

  it('pauses while the key is forgotten and resumes with a new key', async () => {
    ticketReplies = [pending()];
    const view = renderView();
    await submitValidTicket();

    view.rerender(<CustomerView apiKey={null} onKeyChange={vi.fn()} />);
    await advance(POLL_INTERVAL_MS * 5);
    expect(pollCount()).toBe(0);
    expect(screen.getByText('Set the Tickets key to keep checking for the answer.')).toBeInTheDocument();

    ticketReplies = [answered()];
    view.rerender(<CustomerView apiKey="sp_TEST-other-key-not-real" onKeyChange={vi.fn()} />);
    await advance(POLL_INTERVAL_MS);
    expect(pollCount()).toBe(1);
    expect(headersOf(fetchMock.mock.calls.at(-1)?.[1])['X-Api-Key']).toBe('sp_TEST-other-key-not-real');
    expect(screen.getByText(ANSWER)).toBeInTheDocument();
  });

  it('leaves no timers after unmount', async () => {
    const view = renderView();
    await submitValidTicket();
    await advance(POLL_INTERVAL_MS);
    expect(vi.getTimerCount()).toBeGreaterThan(0);

    view.unmount();

    expect(vi.getTimerCount()).toBe(0);
    const polls = pollCount();
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * 10);
    expect(pollCount()).toBe(polls);
  });
});
