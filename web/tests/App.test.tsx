import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it } from 'vitest';
import { App } from '../src/App';
import { APPROVER_KEY, TICKETS_KEY, headersOf, json, stubFetch, type FetchMock } from './helpers';

let fetchMock: FetchMock;

beforeEach(() => {
  fetchMock = stubFetch();
  fetchMock.mockImplementation(async (url) =>
    url === '/api/tickets' ? json(202, { id: 't-1', status: 'Pending' }) : json(200, { items: [] }),
  );
  localStorage.clear();
  sessionStorage.clear();
});

function panel(name: 'customer' | 'operator'): HTMLElement {
  const element = document.getElementById(`panel-${name}`);
  if (element === null) {
    throw new Error(`no ${name} panel`);
  }

  return element;
}

async function setKey(user: ReturnType<typeof userEvent.setup>, label: string, key: string) {
  await user.type(screen.getByLabelText(label), key);
  await user.click(screen.getByRole('button', { name: 'Use key' }));
}

function cookies(): string {
  return document.cookie;
}

describe('App', () => {
  it('has a Customer and an Operator tab', async () => {
    const user = userEvent.setup();
    render(<App />);

    expect(screen.getByRole('tab', { name: 'Customer' })).toHaveAttribute('aria-selected', 'true');
    expect(panel('operator')).not.toBeVisible();

    await user.click(screen.getByRole('tab', { name: 'Operator' }));

    expect(screen.getByRole('tab', { name: 'Operator' })).toHaveAttribute('aria-selected', 'true');
    expect(panel('customer')).not.toBeVisible();
    expect(panel('operator')).toBeVisible();
  });

  it('keeps keys in memory only and never shows them', async () => {
    const user = userEvent.setup();
    render(<App />);

    const input = screen.getByLabelText('Tickets key');
    expect(input).toHaveAttribute('type', 'password');
    expect(input).toHaveAttribute('autocomplete', 'off');
    await setKey(user, 'Tickets key', TICKETS_KEY);
    expect(screen.getByText('Key set')).toBeInTheDocument();

    await user.type(screen.getByLabelText('Requester id'), 'usr-1');
    await user.type(screen.getByLabelText('Subject'), 'S');
    await user.type(screen.getByLabelText('Message'), 'B');
    await user.click(screen.getByRole('button', { name: 'Submit ticket' }));
    await screen.findByText('Ticket t-1');
    expect(headersOf(fetchMock.mock.calls[0]?.[1])['X-Api-Key']).toBe(TICKETS_KEY);

    await user.click(screen.getByRole('tab', { name: 'Operator' }));
    await setKey(user, 'RefundApprover key', APPROVER_KEY);
    await user.click(screen.getByRole('button', { name: 'Refresh' }));
    await screen.findByText('No pending refund requests.');
    expect(headersOf(fetchMock.mock.calls.at(-1)?.[1])['X-Api-Key']).toBe(APPROVER_KEY);

    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
    expect(cookies()).toBe('');
    const html = document.documentElement.outerHTML;
    expect(html).not.toContain(TICKETS_KEY);
    expect(html).not.toContain(APPROVER_KEY);
    for (const element of document.querySelectorAll('input, textarea')) {
      expect((element as HTMLInputElement).value).not.toContain('sp_');
    }
  });

  it('"Forget key" clears the key and disables later actions', async () => {
    const user = userEvent.setup();
    render(<App />);
    await user.click(screen.getByRole('tab', { name: 'Operator' }));
    await setKey(user, 'RefundApprover key', APPROVER_KEY);
    expect(screen.getByRole('button', { name: 'Refresh' })).toBeEnabled();

    await user.click(screen.getByRole('button', { name: 'Forget key' }));

    expect(screen.getByRole('button', { name: 'Refresh' })).toBeDisabled();
    expect(screen.getByLabelText('RefundApprover key')).toHaveValue('');
    expect(screen.queryByText('Key set')).not.toBeInTheDocument();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('keeps both keys when switching views', async () => {
    const user = userEvent.setup();
    render(<App />);
    await setKey(user, 'Tickets key', TICKETS_KEY);
    await user.click(screen.getByRole('tab', { name: 'Operator' }));
    await setKey(user, 'RefundApprover key', APPROVER_KEY);

    await user.click(screen.getByRole('tab', { name: 'Customer' }));
    expect(screen.getByRole('button', { name: 'Submit ticket' })).toBeEnabled();
    await user.click(screen.getByRole('tab', { name: 'Operator' }));
    expect(screen.getByRole('button', { name: 'Refresh' })).toBeEnabled();
    expect(screen.getAllByText('Key set')).toHaveLength(2);
  });

  it('does not accept an empty key', async () => {
    render(<App />);

    expect(screen.getByRole('button', { name: 'Use key' })).toBeDisabled();
  });
});
