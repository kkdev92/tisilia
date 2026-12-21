/** One cooperative epoch-millisecond budget across preparation, provider, I/O and decoding. */
export class BudgetEnded extends Error {
  constructor(readonly kind: "cancelled" | "timeout") { super(kind); }
}

export class ExecutionBudget {
  readonly deadline: number;
  readonly signal: AbortSignal;
  private readonly controller = new AbortController();
  private readonly pending = new Set<(error: BudgetEnded) => void>();
  private terminal?: BudgetEnded;
  private timer?: ReturnType<typeof setTimeout>;
  private readonly abort = (): void => { this.stop("cancelled"); };

  constructor(readonly timeoutMs: number, private readonly userSignal?: AbortSignal, readonly now: () => number = Date.now) {
    this.deadline = now() + timeoutMs;
    this.signal = this.controller.signal;
    if (userSignal?.aborted) { this.stop("cancelled"); }
    else {
      userSignal?.addEventListener("abort", this.abort, { once: true });
      this.timer = setTimeout(() => this.stop("timeout"), timeoutMs);
    }
  }

  private stop(kind: "cancelled" | "timeout"): void {
    if (this.terminal !== undefined) { return; }
    this.terminal = new BudgetEnded(kind);
    for (const reject of this.pending) { reject(this.terminal); }
    this.pending.clear();
    this.controller.abort();
  }

  check(): void {
    if (this.terminal === undefined) {
      if (this.userSignal?.aborted) { this.stop("cancelled"); }
      else if (this.now() >= this.deadline) { this.stop("timeout"); }
    }
    if (this.terminal !== undefined) { throw this.terminal; }
  }

  async wait<T>(start: () => T | PromiseLike<T>): Promise<T> {
    this.check();
    // Racing every read against one unresolved promise retains callbacks for the entire stream.
    // Keep only active waits, and handle a late rejection even if cancellation has already won.
    let cancel!: (error: BudgetEnded) => void;
    try {
      return await new Promise<T>((resolve, reject) => {
        cancel = reject;
        this.pending.add(cancel);
        void Promise.resolve().then(() => { this.check(); return start(); }).then(resolve, reject);
      });
    } finally {
      this.pending.delete(cancel);
      // A synchronous source can cross the deadline before the timer runs, even when it throws.
      this.check();
    }
  }

  dispose(): void {
    if (this.timer !== undefined) { clearTimeout(this.timer); }
    this.userSignal?.removeEventListener("abort", this.abort);
  }
}

/** Cleanup is best-effort: its failure or non-completion cannot replace the primary outcome. */
export function discard(start: () => unknown): void {
  try { void Promise.resolve(start()).catch(() => {}); } catch { /* preserve primary failure */ }
}
