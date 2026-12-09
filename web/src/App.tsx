import { useState } from 'react';
import { CustomerView } from './customer/CustomerView';
import { OperatorView } from './operator/OperatorView';

type View = 'customer' | 'operator';

/**
 * Two views behind tab buttons. Both API keys live only here, in React state: never in Web Storage or cookies, so a
 * reload or a closed tab forgets them. Both views stay mounted, so switching keeps keys, tickets and lists.
 */
export function App() {
  const [view, setView] = useState<View>('customer');
  const [ticketsKey, setTicketsKey] = useState<string | null>(null);
  const [approverKey, setApproverKey] = useState<string | null>(null);

  const tab = (id: View, label: string) => (
    <button
      type="button"
      role="tab"
      id={`tab-${id}`}
      aria-controls={`panel-${id}`}
      aria-selected={view === id}
      onClick={() => setView(id)}
    >
      {label}
    </button>
  );

  return (
    <>
      <header className="app-header">
        <h1>SupportPilot demo</h1>
        <nav role="tablist" aria-label="Views">
          {tab('customer', 'Customer')}
          {tab('operator', 'Operator')}
        </nav>
      </header>
      <main>
        <div role="tabpanel" id="panel-customer" aria-labelledby="tab-customer" hidden={view !== 'customer'}>
          <CustomerView apiKey={ticketsKey} onKeyChange={setTicketsKey} />
        </div>
        <div role="tabpanel" id="panel-operator" aria-labelledby="tab-operator" hidden={view !== 'operator'}>
          <OperatorView apiKey={approverKey} onKeyChange={setApproverKey} />
        </div>
      </main>
    </>
  );
}
