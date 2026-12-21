import { useState } from 'react';
import type { RateLimitHold } from '../../signalr/types';
import { hubErrorMessage } from '../../signalr/hubError';
import { resetTime } from './resetTime';
import './RateLimit.css';

/** Who the limit is of (#623): the account its hold names, the email logged in to it when the server could read one. */
const ofAccount = (hold: RateLimitHold) => hold.Account ? ` (${hold.Account})` : '';

/**
 * A session its account's rate limit holds (#596): "limited until 15:50". The server sends it on then, with what the
 * user sent it meanwhile, which the title says is waiting, as it does when another account is logged in (#623). Nothing
 * when no limit holds it.
 */
export function RateLimitMark({ hold }: { hold?: RateLimitHold | null }) {
  if (!hold) return null;
  const until = resetTime(hold.Until);
  const title = hold.Held
    ? `Its account's rate limit${ofAccount(hold)} holds it; what you sent goes at ${until}`
    : `Its account's rate limit${ofAccount(hold)} ${hold.Stopped ? 'stopped' : 'holds'} it; it carries on at ${until}`;
  return <span className="rate-limit-mark" title={title} aria-label={`limited until ${until}`}>limited until {until}</span>;
}

/**
 * The held session's mark, with "Send anyway" (#623): sends it on without waiting for the reset, for a change the server
 * cannot see (an API key, say). If claude is refused again, it is held again.
 */
export function RateLimitHeld({ hold, onSendAnyway }: { hold?: RateLimitHold | null; onSendAnyway: () => Promise<void> }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  if (!hold) return null;
  const anyway = async () => {
    setBusy(true);
    setError(null);
    try { await onSendAnyway(); } catch (err) { setError(hubErrorMessage(err)); } finally { setBusy(false); }
  };
  return (
    <span className="rate-limit-held">
      <RateLimitMark hold={hold} />
      <button className="btn btn-secondary rate-limit-send-anyway" onClick={() => void anyway()} disabled={busy}
        title="Send it on now, without waiting for the reset: if the account is still limited, it is held again">
        Send anyway
      </button>
      {error && <span className="rate-limit-error" role="alert">{error}</span>}
    </span>
  );
}
