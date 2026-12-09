import { useState } from 'react';
import { gatewayClient, type GatewayClient } from '../api/gatewayClient';
import { errorMessage } from '../api/messages';
import type { RefundRequest } from '../api/types';
import { KeyField } from '../components/KeyField';
import { RefundCard } from './RefundCard';

interface OperatorViewProps {
  apiKey: string | null;
  onKeyChange: (key: string | null) => void;
  client?: GatewayClient;
}

/**
 * The operator console: list the tenant's pending refund requests with a RefundApprover key, read the ticket behind
 * each one, and approve or reject it. The list is read on Refresh only, because the endpoint is rate-limited.
 */
export function OperatorView({ apiKey, onKeyChange, client = gatewayClient }: OperatorViewProps) {
  const [requests, setRequests] = useState<RefundRequest[] | null>(null);
  const [version, setVersion] = useState(0);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function refresh() {
    if (apiKey === null || loading) {
      return;
    }

    setLoading(true);
    setError(null);
    try {
      const result = await client.listRefundRequests(apiKey);
      if (result.ok) {
        setRequests(result.data.items);
        // New cards for a new list: decisions and open forms from the old one do not carry over.
        setVersion((current) => current + 1);
      } else {
        setError(errorMessage(result.error));
      }
    } finally {
      setLoading(false);
    }
  }

  return (
    <section className="view" aria-label="Operator view">
      <KeyField label="RefundApprover key" isSet={apiKey !== null} onChange={onKeyChange} />
      <div className="toolbar">
        <h2>Pending refund requests</h2>
        <button type="button" disabled={apiKey === null || loading} onClick={() => void refresh()}>
          Refresh
        </button>
      </div>
      {apiKey === null && <p className="notice">Set the RefundApprover key to read and decide refund requests.</p>}
      {error !== null && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
      {requests !== null && requests.length === 0 && <p className="notice">No pending refund requests.</p>}
      {requests !== null && requests.length > 0 && (
        <ul className="refund-requests">
          {requests.map((request) => (
            <RefundCard key={`${version}:${request.id}`} request={request} apiKey={apiKey} client={client} />
          ))}
        </ul>
      )}
    </section>
  );
}
