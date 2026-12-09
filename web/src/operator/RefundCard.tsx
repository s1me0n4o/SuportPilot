import { useRef, useState } from 'react';
import type { ApiError, ApiResult, GatewayClient } from '../api/gatewayClient';
import { errorMessage } from '../api/messages';
import type { RefundRequest, RefundTicket } from '../api/types';
import { UntrustedText } from '../components/UntrustedText';
import { approvalAmountError, formatAmount, formatDecimalText } from './amounts';

export const AWAITING_SECOND_APPROVER = 'Awaiting a second, different approver';
const AMOUNT_EXCEEDS_REMAINING = 'amount_exceeds_remaining';

type Mode =
  | { kind: 'idle' }
  | { kind: 'approveForm'; input: string; error: string | null }
  | { kind: 'approveConfirm'; input: string }
  | { kind: 'rejectConfirm' };

interface RefundCardProps {
  request: RefundRequest;
  apiKey: string | null;
  client: GatewayClient;
}

function decisionErrorMessage(error: ApiError, currency: string): string {
  if (error.kind === 'conflict' && error.code === AMOUNT_EXCEEDS_REMAINING && error.remainingAmount !== undefined) {
    return `${errorMessage(error)} Remaining: ${formatAmount(error.remainingAmount, currency)}.`;
  }

  return errorMessage(error);
}

function approvals(request: RefundRequest): string {
  const count = `${request.approvedBy.length} of ${request.requiredApprovals} approvals`;
  return request.approvedBy.length > 0 ? `${count}: ${request.approvedBy.join(', ')}` : count;
}

/**
 * One refund request: its facts and amounts, the customer's claim and (on demand) the ticket text, and the approve and
 * reject actions, each behind a confirm step. Only one request per card is in flight at a time.
 */
export function RefundCard({ request: listed, apiKey, client }: RefundCardProps) {
  const [decided, setDecided] = useState<RefundRequest | null>(null);
  const [mode, setMode] = useState<Mode>({ kind: 'idle' });
  const [busy, setBusy] = useState(false);
  const inFlight = useRef(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [ticket, setTicket] = useState<RefundTicket | null>(null);
  const [ticketError, setTicketError] = useState<string | null>(null);

  const request = decided ?? listed;
  const pending = request.status === 'Pending';
  const disabled = busy || apiKey === null;

  async function run<T>(call: (key: string) => Promise<ApiResult<T>>): Promise<ApiResult<T> | null> {
    if (apiKey === null || inFlight.current) {
      return null;
    }

    inFlight.current = true;
    setBusy(true);
    try {
      return await call(apiKey);
    } finally {
      inFlight.current = false;
      setBusy(false);
    }
  }

  async function showTicket() {
    setTicketError(null);
    const result = await run((key) => client.getRefundTicket(key, request.id));
    if (result === null) {
      return;
    }

    if (result.ok) {
      setTicket(result.data);
    } else {
      setTicketError(errorMessage(result.error));
    }
  }

  async function decide(action: 'approve' | 'reject', input?: string) {
    setError(null);
    setMessage(null);
    const result = await run((key) =>
      action === 'approve'
        ? client.approveRefund(key, request.id, input === '' ? undefined : input)
        : client.rejectRefund(key, request.id),
    );
    if (result === null) {
      return;
    }

    setMode({ kind: 'idle' });
    if (result.ok) {
      setDecided(result.data);
      setMessage(
        result.data.status === 'Pending'
          ? AWAITING_SECOND_APPROVER
          : `Decision recorded: ${result.data.status}. It leaves the pending list on the next Refresh.`,
      );
    } else {
      setError(decisionErrorMessage(result.error, request.currency));
    }
  }

  function continueApprove(input: string) {
    const amountError = approvalAmountError(input, request.amount, request.remainingAmount, request.currency);
    setMode(amountError === null ? { kind: 'approveConfirm', input } : { kind: 'approveForm', input, error: amountError });
  }

  const confirmAmount = (input: string) =>
    input === '' ? formatAmount(request.amount, request.currency) : `${formatDecimalText(input)} ${request.currency}`;

  return (
    <li className="refund-card" aria-label={`Refund request ${request.id}`}>
      <dl className="facts">
        <dt>Order</dt>
        <dd>{request.orderId}</dd>
        <dt>Payments</dt>
        <dd>{request.paymentIds.join(', ')}</dd>
        <dt>Kind</dt>
        <dd>{request.kind}</dd>
        <dt>Requester</dt>
        <dd>{request.requesterId}</dd>
        <dt>Created</dt>
        <dd>
          <time dateTime={request.createdAt}>{request.createdAt}</time>
        </dd>
        <dt>Status</dt>
        <dd>{request.status}</dd>
      </dl>
      <dl className="amounts">
        <dt>Proposed amount</dt>
        <dd>{formatAmount(request.amount, request.currency)}</dd>
        <dt>Approved amount</dt>
        <dd>{request.approvedAmount === null ? 'none yet' : formatAmount(request.approvedAmount, request.currency)}</dd>
        <dt>Already refunded</dt>
        <dd>{formatAmount(request.refundedAmount, request.currency)}</dd>
        <dt>Reserved by other approved requests</dt>
        <dd>{formatAmount(request.reservedAmount, request.currency)}</dd>
        <dt>Remaining</dt>
        <dd>{formatAmount(request.remainingAmount, request.currency)}</dd>
        <dt>Approvals</dt>
        <dd>{approvals(request)}</dd>
      </dl>

      <UntrustedText
        label="Customer's claim (unchecked, model-written): check it against the ticket"
        text={request.reason}
      />

      {ticket === null ? (
        <button type="button" disabled={disabled} onClick={() => void showTicket()}>
          Show ticket
        </button>
      ) : (
        <div className="refund-ticket">
          <UntrustedText label="Ticket text (customer-written)" text={`${ticket.subject}\n\n${ticket.body}`} />
        </div>
      )}
      {ticketError !== null && (
        <p className="error" role="alert">
          {ticketError}
        </p>
      )}

      {pending && mode.kind === 'idle' && (
        <div className="actions">
          <button type="button" disabled={disabled} onClick={() => setMode({ kind: 'approveForm', input: '', error: null })}>
            Approve…
          </button>
          <button type="button" disabled={disabled} onClick={() => setMode({ kind: 'rejectConfirm' })}>
            Reject…
          </button>
        </div>
      )}

      {pending && mode.kind === 'approveForm' && (
        <form
          className="actions"
          onSubmit={(event) => {
            event.preventDefault();
            continueApprove(mode.input);
          }}
        >
          <label>
            Amount to approve ({request.currency}, empty for the full amount)
            <input
              inputMode="decimal"
              autoComplete="off"
              value={mode.input}
              onChange={(event) => setMode({ kind: 'approveForm', input: event.target.value.trim(), error: null })}
            />
          </label>
          {mode.error !== null && (
            <p className="error" role="alert">
              {mode.error}
            </p>
          )}
          <button type="submit" disabled={disabled}>
            Continue
          </button>
          <button type="button" onClick={() => setMode({ kind: 'idle' })}>
            Cancel
          </button>
        </form>
      )}

      {pending && mode.kind === 'approveConfirm' && (
        <div className="actions confirm">
          <button type="button" disabled={disabled} onClick={() => void decide('approve', mode.input)}>
            Confirm approve {confirmAmount(mode.input)}
          </button>
          <button type="button" disabled={busy} onClick={() => setMode({ kind: 'idle' })}>
            Cancel
          </button>
        </div>
      )}

      {pending && mode.kind === 'rejectConfirm' && (
        <div className="actions confirm">
          <button type="button" disabled={disabled} onClick={() => void decide('reject')}>
            Confirm reject
          </button>
          <button type="button" disabled={busy} onClick={() => setMode({ kind: 'idle' })}>
            Cancel
          </button>
        </div>
      )}

      {message !== null && (
        <p className="notice" role="status">
          {message}
        </p>
      )}
      {error !== null && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
    </li>
  );
}
