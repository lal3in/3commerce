// Skeleton matching the cart layout (title, line rows, summary) so there is no layout shift (components.md §5).
export default function Loading() {
  return (
    <div className="animate-pulse space-y-4" aria-busy="true" data-testid="loading-cart">
      <div className="h-7 w-40 rounded bg-neutral-200" />
      <div className="h-20 rounded bg-neutral-100" />
      <div className="h-20 rounded bg-neutral-100" />
      <div className="ml-auto h-10 w-48 rounded bg-neutral-200" />
    </div>
  );
}
