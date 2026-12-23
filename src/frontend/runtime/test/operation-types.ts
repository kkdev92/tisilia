// Compile-time checks, run by `npm run typecheck` (no runtime part): what the types of a generated operation do in the functions
// that take it, and that a descriptor without them is taken as before.
import {
  decodeResponse, download, execute, executeWithRaw, fetchResponse, prepareRequest, subscribe,
  type ClientOptions, type DownloadResult, type EventSink, type OperationDescriptor, type OperationResult, type ResponseCaseResult, type RuntimeFailure, type TypedOperation,
} from "../src/index.js";

interface GetArgs { readonly id: number; readonly expand?: boolean }
interface ListArgs { readonly page?: number }
type GetResult = ResponseCaseResult<"user.ok", 200, { readonly name: string }> | ResponseCaseResult<"user.missing", 404, string> | RuntimeFailure;
type EventsResult = ResponseCaseResult<"events.ok", 200, readonly unknown[]> | RuntimeFailure;

type Same<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
const same = <A, B>(_: Same<A, B>): void => undefined;

export async function typed(get: TypedOperation<GetArgs, GetResult>, list: TypedOperation<ListArgs>, events: TypedOperation<GetArgs, EventsResult, bigint>, options: ClientOptions): Promise<void> {
  const result = await execute(get, { id: 1 }, options);
  same<typeof result, GetResult>(true);
  const { result: withRaw } = await executeWithRaw(get, { id: 1, expand: true }, options);
  same<typeof withRaw, GetResult>(true);
  const file = await download(get, { id: 1 }, options, () => {});
  same<typeof file, DownloadResult>(true);
  await subscribe(events, { id: 1 }, options, event => { same<typeof event.data, bigint>(true); });
  const raw = await fetchResponse(get, { id: 1 }, options, prepareRequest(get, { id: 1 }, options));
  const decoded = decodeResponse(get, raw, options);
  same<typeof decoded, GetResult>(true);
  await execute(list, {}, options);

  // @ts-expect-error the id is missing
  await execute(get, {}, options);
  // @ts-expect-error an argument the operation does not have
  await execute(get, { id: 1, expanded: true }, options);
  // @ts-expect-error an optional argument, misspelled
  await execute(list, { pages: 2 }, options);
  // @ts-expect-error the id is a number
  prepareRequest(get, { id: "1" }, options);
  // @ts-expect-error the id is a number
  await download(get, { id: "1" }, options, () => {});
  // @ts-expect-error the id is missing
  await subscribe(events, {}, options, () => {});
  const text: EventSink<string> = () => {};
  // @ts-expect-error the events are not text
  await subscribe(events, { id: 1 }, options, text);
  // @ts-expect-error one operation is not another, whose arguments it does not take
  const other: TypedOperation<ListArgs> = get;
  void other;
}

/** As the documentation shows it: a function over any generated operation. */
export async function timed<TArgs, TResult extends OperationResult>(
  operation: TypedOperation<TArgs, TResult>, args: NoInfer<TArgs>, options: ClientOptions,
): Promise<TResult> {
  const started = performance.now();
  const result = await execute(operation, args, options);
  console.log(operation.id, result.kind, Math.round(performance.now() - started));
  return result;
}

export async function documented(get: TypedOperation<GetArgs, GetResult>, options: ClientOptions): Promise<void> {
  const result = await timed(get, { id: 1 }, options);
  same<typeof result, GetResult>(true);
  // @ts-expect-error the id is missing
  await timed(get, {}, options);
}

export async function untyped(operation: OperationDescriptor, get: TypedOperation<GetArgs, GetResult>, args: unknown, options: ClientOptions): Promise<void> {
  const result = await execute(operation, args, options);
  same<typeof result, OperationResult>(true);
  const decoded = decodeResponse(operation, await fetchResponse(operation, args, options), options);
  same<typeof decoded, OperationResult>(true);
  await subscribe(operation, args, options, event => { same<typeof event.data, unknown>(true); });
  // the type of the data, given where the descriptor has none, and where it has
  await subscribe<number>(operation, args, options, event => { same<typeof event.data, number>(true); });
  await subscribe<unknown>(get, args, options, () => {});
  // a client from before the descriptors had types passes the handler of the application on, which then gives the type
  const numbers: EventSink<number> = () => {};
  await subscribe(operation, args, options, numbers);
  const operations: readonly OperationDescriptor[] = [operation, get];
  void operations;
}
