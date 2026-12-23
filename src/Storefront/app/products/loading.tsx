// Skeleton matching the product page (gallery + buy box) so there is no layout shift (components.md §5).
export default function Loading() {
  return (
    <div className="grid animate-pulse gap-8 md:grid-cols-2" aria-busy="true" data-testid="loading-products">
      <div className="aspect-square rounded bg-neutral-100" />
      <div className="space-y-4">
        <div className="h-8 w-3/4 rounded bg-neutral-200" />
        <div className="h-6 w-24 rounded bg-neutral-200" />
        <div className="h-24 rounded bg-neutral-100" />
        <div className="h-11 w-40 rounded bg-neutral-200" />
      </div>
    </div>
  );
}
