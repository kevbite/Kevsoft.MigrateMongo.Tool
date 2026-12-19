import { collection } from '@kevsoft/migrate-mongo';
import type { Product } from '../lib/products.ts';

const bySku: Partial<Record<keyof Product, 1 | -1>> = { sku: 1 };

export const products = collection('products', c => {
  c.indexes.add(bySku as Record<string, 1 | -1>, { unique: true, name: 'sku_unique' });
});
