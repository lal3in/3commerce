// Skeleton matching the product grid so there is no layout shift (components.md §5).
export default function Loading() {
  return (
    <div className="animate-pulse space-y-6" aria-busy="true" data-testid="loading-search">
      <div className="h-7 w-48 rounded bg-neutral-200" />
      <div className="grid grid-cols-2 gap-4 md:grid-cols-4">
        {Array.from({ length: 8 }, (_, i) => (
          <div key={i} className="h-56 rounded bg-neutral-100" />
        ))}
      </div>
    </div>
  );
}
