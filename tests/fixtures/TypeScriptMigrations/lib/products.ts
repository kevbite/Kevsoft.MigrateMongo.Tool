/** Helpers live outside migrations/ and are imported with their .ts extension, as Node's type stripping needs. */
export interface Product {
  _id: string;
  sku: string;
  price: number;
}

export const catalogue: readonly Product[] = [
  { _id: 'widget', sku: 'W-001', price: 5 },
  { _id: 'gadget', sku: 'G-001', price: 12 },
];
