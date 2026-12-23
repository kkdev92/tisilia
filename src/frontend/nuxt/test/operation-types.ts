// Compile-time checks, run by `npm run typecheck` (no runtime part): useTisiliaOperation takes the types of its arguments and of its
// result from the generated operation, and still takes them as type arguments.
import type { OperationDescriptor, OperationResult, ResponseCaseResult, RuntimeFailure, TypedOperation } from "@kkdev92/tisilia-runtime";
import { computed, ref } from "vue";
import type { HydratedResult } from "../src/runtime/core.js";
import { useTisiliaOperation, type TisiliaApi } from "../src/runtime/composables/operation.js";

interface GetArgs { readonly id: number; readonly expand?: boolean }
type GetResult = ResponseCaseResult<"user.ok", 200, { readonly name: string }> | RuntimeFailure;

type Same<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
const same = <A, B>(_: Same<A, B>): void => undefined;

export async function typed(api: TisiliaApi, get: TypedOperation<GetArgs, GetResult>): Promise<void> {
  const id = ref(1);
  const user = await useTisiliaOperation(api, get, { id: 1 });
  same<typeof user.result.value, HydratedResult<GetResult> | undefined>(true);
  same<typeof user.serverResult.value, GetResult | undefined>(true);
  // the arguments as a ref, computed or a getter
  await useTisiliaOperation(api, get, ref({ id: 1 }));
  await useTisiliaOperation(api, get, computed(() => ({ id: id.value })));
  await useTisiliaOperation(api, get, () => ({ id: id.value, expand: true }), { key: "user" });

  // @ts-expect-error the id is missing
  await useTisiliaOperation(api, get, {});
  // @ts-expect-error an argument the operation does not have
  await useTisiliaOperation(api, get, { id: 1, expanded: true });
  // @ts-expect-error the id is a number
  await useTisiliaOperation(api, get, () => ({ id: "1" }));
}

export async function given(api: TisiliaApi, get: TypedOperation<GetArgs, GetResult>, operation: OperationDescriptor): Promise<void> {
  const user = await useTisiliaOperation<GetArgs, GetResult>(api, get, { id: 1 });
  same<typeof user.serverResult.value, GetResult | undefined>(true);
  const other = await useTisiliaOperation<GetArgs, GetResult>(api, operation, { id: 1 });
  same<typeof other.serverResult.value, GetResult | undefined>(true);
  const unknown = await useTisiliaOperation(api, operation, { anything: 1 });
  same<typeof unknown.serverResult.value, OperationResult | undefined>(true);
  // @ts-expect-error the type arguments of another operation
  await useTisiliaOperation<{ readonly name: string }, GetResult>(api, get, { name: "a" });
}
