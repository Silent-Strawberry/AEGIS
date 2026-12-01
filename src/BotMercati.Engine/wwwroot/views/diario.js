import { h } from '../ui.js';

export const title = 'Diario';
export function mount(root) { root.append(h('p', { class: 'empty', text: 'Vista in costruzione.' })); }
