import { createContext } from 'react';

/** Hide personal summaries while the shell reconciles its two reads.
 * Other work, such as a partially filled server form, can stay mounted. */
export const PersonalWorkspacePending = createContext(false);

type ReceiptAvailability = 'ready' | 'restoring' | 'unavailable';

/** One authenticated shell's notification lifecycle. */
export class PersonalRevokeReceiptGate {
  availability: ReceiptAvailability = 'unavailable';
  private listeners = new Set<(availability: ReceiptAvailability) => void>();

  setAvailability(availability: ReceiptAvailability) {
    this.availability = availability;
    for (const listener of this.listeners) listener(availability);
  }

  subscribe(listener: (availability: ReceiptAvailability) => void) {
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  }
}

export const PersonalRevokeReceipts = createContext<PersonalRevokeReceiptGate | null>(null);
