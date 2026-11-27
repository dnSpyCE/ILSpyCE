// Copyright (c) 2011 AlphaSierraPapa for the SharpDevelop Team
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System.Linq;
using System.Text;
using dnlib.DotNet;
using ICSharpCode.NRefactory.CSharp;

namespace ICSharpCode.Decompiler.Ast.Transforms {
	/// <summary>
	/// Adds a cast to the parameter type of <c>null</c> arguments when the called method is
	/// overloaded. Without the cast such calls are ambiguous (CS0121), e.g.
	/// <c>JsonSerializer.Deserialize&lt;T&gt;(json, null)</c>.
	/// </summary>
	sealed class AddNullArgumentCasts : IAstTransformPoolObject {
		readonly StringBuilder stringBuilder = new StringBuilder();

		public void Reset(DecompilerContext context) {
		}

		public void Run(AstNode node) {
			if (node is null || node.IsNull)
				return;
			foreach (var invocation in node.DescendantsAndSelf.OfType<InvocationExpression>().ToList()) {
				AddCasts(invocation);
			}
		}

		void AddCasts(InvocationExpression invocation) {
			IMethod method = invocation.Annotation<IMethod>();
			if (method is null || method.MethodSig is null)
				return;
			var parameters = method.MethodSig.Params;
			if (parameters.Count == 0 || invocation.Arguments.Count != parameters.Count)
				return;
			if (!invocation.Arguments.Any(a => a is NullReferenceExpression))
				return;
			if (!HasOverloads(method))
				return;
			var arguments = invocation.Arguments.ToList();
			for (int i = 0; i < arguments.Count; i++) {
				if (!(arguments[i] is NullReferenceExpression))
					continue;
				TypeSig parameterType = parameters[i];
				if (!CanCast(parameterType))
					continue;
				var astType = AstBuilder.ConvertType(parameterType, stringBuilder);
				Expression argument = arguments[i];
				argument.ReplaceWith(new CastExpression(astType, (Expression)argument.Clone()));
			}
		}

		static bool HasOverloads(IMethod method) {
			TypeDef declaringType = method.DeclaringType.ResolveTypeDef();
			if (declaringType is null) {
				// The overloads can't be inspected (e.g. the referenced assembly isn't available).
				// The cast is harmless, a missing one would be a compile error, so add it.
				return true;
			}
			int count = 0;
			foreach (var other in declaringType.Methods) {
				if (other.Name != method.Name || other.MethodSig is null)
					continue;
				if (other.MethodSig.Params.Count != method.MethodSig.Params.Count)
					continue;
				if (++count > 1)
					return true;
			}
			return false;
		}

		static bool CanCast(TypeSig type) {
			if (type is null)
				return false;
			if (type.ContainsGenericParameter)
				return false;
			if (type.IsValueType)
				return false;
			if (type.ElementType == ElementType.Object)
				return false;
			return true;
		}
	}
}
