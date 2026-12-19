import { defineMigration } from '@kevsoft/migrate-mongo';
import type { Db, MigrationContext } from '@kevsoft/migrate-mongo';
import { catalogue, type Product } from '../lib/products.ts';

export default defineMigration({
  async up(db: Db, context: MigrationContext): Promise<void> {
    const result = await db.collection('products').insertMany(catalogue as Product[]);
    context.results.set('inserted', result.insertedCount satisfies number);
  },

  async down(db: Db): Promise<void> {
    const ids: string[] = catalogue.map((product: Product) => product._id);
    await db.collection('products').deleteMany({ _id: { $in: ids } });
  },
});
