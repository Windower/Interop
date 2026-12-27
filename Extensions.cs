using System;
using System.Collections.Generic;
using System.Linq;

namespace Windower.Interop;

internal static class Extensions {
	public static Int32? IndexOf<T>(this IEnumerable<T> enumerable, Func<T, Boolean> predicate) where T : struct {
		foreach (var (index, element) in enumerable.Index()) {
			if (predicate(element)) {
				return index;
			}
		}

		return null;
	}
}
