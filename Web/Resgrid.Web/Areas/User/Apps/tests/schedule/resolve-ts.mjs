// Lets `node --test --experimental-strip-types` run the Apps' TypeScript sources as Vite sees them: a relative import without an
// extension ("./time") resolves to the .ts file next to it. Used only by the schedule logic tests (no packages; Node 22.6+).
import * as nodeModule from 'node:module';

const bare = (specifier) => (specifier.startsWith('./') || specifier.startsWith('../')) && !/\.[cm]?[jt]sx?$/.test(specifier);

if (typeof nodeModule.registerHooks === 'function') {
  nodeModule.registerHooks({
    resolve(specifier, context, nextResolve) {
      if (bare(specifier)) {
        try {
          return nextResolve(`${specifier}.ts`, context);
        } catch {
          // fall through to the default resolution
        }
      }
      return nextResolve(specifier, context);
    },
  });
} else {
  // Node before 22.15: the asynchronous hooks, registered from a data: URL module.
  const hooks = `
    const bare = ${bare.toString()};
    export async function resolve(specifier, context, nextResolve) {
      if (bare(specifier)) {
        try { return await nextResolve(specifier + '.ts', context); } catch {}
      }
      return nextResolve(specifier, context);
    }`;
  nodeModule.register(`data:text/javascript,${encodeURIComponent(hooks)}`);
}
