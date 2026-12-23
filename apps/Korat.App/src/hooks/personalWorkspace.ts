import { createContext } from 'react';

/** Hide personal summaries while the shell reconciles its two reads.
 * Other work, such as a partially filled server form, can stay mounted. */
export const PersonalWorkspacePending = createContext(false);
