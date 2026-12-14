namespace Reglet;

/// <summary>
/// builds the tagged PDF structure tree (phase Q, Q01/Q02): <c>/StructTreeRoot</c> with a
/// <c>/Document</c> element and paragraphs, headings, tables and figures. The
/// marked-content sections of the content refer via <c>/MCID</c> and the parent tree to
/// the structure elements.
/// </summary>
/// <remarks>
/// containers (table, row, cell) carry child elements, content elements (paragraph,
/// heading, figure) carry an MCR reference to their marked-content sequence.
/// </remarks>
internal sealed class PdfStructureTree
{
    private sealed class Element
    {
        public required int Object { get; init; }

        public required string Role { get; init; }

        /// <summary>The scope of a header cell, written as <c>/A &lt;&lt;/O /Table /Scope ...&gt;&gt;</c>.</summary>
        public string? Scope { get; init; }

        public string? Alt { get; init; }

        public required int Parent { get; init; }

        public required int Page { get; init; }

        public List<int> Children { get; } = [];

        public (int Page, int Mcid)? Content { get; set; }

        /// <summary>The annotation this element stands for (an object reference, OBJR), its page.</summary>
        public (int Annotation, int Page)? Reference { get; set; }

        /// <summary>The kids of an element of a <see cref="PdfTag"/>: elements, marked content and annotations by key, then in the order they came.</summary>
        public List<(long Key, int Order, Action<PdfTokenWriter> Write)> Ordered { get; } = [];
    }

    private readonly PdfFileWriter _file;
    private readonly int _rootObject;
    private readonly Element _document;
    private readonly Dictionary<int, Element> _elements = [];
    private readonly Stack<Element> _stack = [];
    private readonly Dictionary<int, List<int>> _parentTree = [];

    /// <summary>The parent tree entries of annotations: their /StructParent key and their element.</summary>
    private readonly Dictionary<int, int> _annotationKeys = [];
    private int _nextKey;

    // The elements of the tags drawn so far, the elements of the annotations of tags not yet written, the order of kids.
    private readonly Dictionary<PdfTag, Element> _tagged = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, Element> _taggedAnnotations = [];
    private int _order;

    public PdfStructureTree(PdfFileWriter file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _file = file;
        _rootObject = file.ReserveObject();
        var documentObject = file.ReserveObject();
        _document = new Element { Object = documentObject, Role = "Document", Parent = _rootObject, Page = 0 };
        _elements[documentObject] = _document;
        _stack.Push(_document);
    }

    public int RootObject => _rootObject;

    /// <summary>Starts a new page and returns its StructParents key.</summary>
    public int BeginPage()
    {
        var key = _nextKey++;
        _parentTree[key] = [];
        return key;
    }

    /// <summary>
    /// starts a content element (paragraph, heading, figure). Returns the MCID for the
    /// marked-content sequence.
    /// </summary>
    public int BeginContent(string role, string? alt, int pageObject, int structParents)
    {
        var parent = _stack.Peek();
        var element = new Element
        {
            Object = _file.ReserveObject(),
            Role = role,
            Alt = alt,
            Parent = parent.Object,
            Page = pageObject,
        };
        _elements[element.Object] = element;
        parent.Children.Add(element.Object);

        var mcid = _parentTree[structParents].Count;
        _parentTree[structParents].Add(element.Object);
        element.Content = (pageObject, mcid);
        _stack.Push(element);
        return mcid;
    }

    /// <summary>Starts a container element (table, row, cell).</summary>
    public void BeginContainer(string role, int pageObject)
    {
        var parent = _stack.Peek();
        var element = new Element
        {
            Object = _file.ReserveObject(),
            Role = role,
            Parent = parent.Object,
            Page = pageObject,
        };
        _elements[element.Object] = element;
        parent.Children.Add(element.Object);
        _stack.Push(element);
    }

    /// <summary>
    /// Adds an element for an annotation (a form field's widget, ISO 32000-1 14.7.4.3) at the current place of the
    /// reading order and returns its element and the /StructParent key the annotation takes; <see cref="SetReference"/>
    /// names the annotation once it is written, <see cref="Remove"/> takes the element back when it is not.
    /// </summary>
    public (int Element, int Key) AddAnnotation(string role, string? alt, int pageObject)
    {
        var parent = _stack.Peek();
        var element = new Element
        {
            Object = _file.ReserveObject(),
            Role = role,
            Alt = alt,
            Parent = parent.Object,
            Page = pageObject,
        };
        _elements[element.Object] = element;
        parent.Children.Add(element.Object);
        var key = _nextKey++;
        _annotationKeys[key] = element.Object;
        return (element.Object, key);
    }

    /// <summary>Names the annotation an element of <see cref="AddAnnotation"/> stands for.</summary>
    public void SetReference(int element, int annotation, int pageObject) => _elements[element].Reference = (annotation, pageObject);

    /// <summary>Takes back an element of <see cref="AddAnnotation"/> whose annotation was not written.</summary>
    public void Remove(int element, int key)
    {
        if (_elements.Remove(element, out var removed) && _elements.TryGetValue(removed.Parent, out var parent))
        {
            parent.Children.Remove(element);
        }

        _annotationKeys.Remove(key);
    }

    /// <summary>The element of a tag, made with those of its parents when content is first drawn for it.</summary>
    private Element Tagged(PdfTag tag, int pageObject)
    {
        if (_tagged.TryGetValue(tag, out var known))
        {
            return known;
        }

        // The parents first, without recursion (a deep document).
        var missing = new Stack<PdfTag>();
        for (var current = tag; current is not null && !_tagged.ContainsKey(current); current = current.Parent)
        {
            missing.Push(current);
        }

        Element element = _document;
        while (missing.TryPop(out var next))
        {
            var parent = next.Parent is null ? _document : _tagged[next.Parent];
            element = new Element { Object = _file.ReserveObject(), Role = next.Role, Alt = next.Alt, Scope = next.Scope, Parent = parent.Object, Page = pageObject };
            _elements[element.Object] = element;
            _tagged[next] = element;
            var reference = element.Object;
            parent.Ordered.Add((next.Key, _order++, kids => kids.WriteReference(reference)));
        }

        return element;
    }

    /// <summary>Starts marked content of a tag's element on a page; returns its MCID. <paramref name="key"/> places it among the element's kids.</summary>
    public int BeginTagged(PdfTag tag, long key, int pageObject, int structParents)
    {
        var element = Tagged(tag, pageObject);
        var mcid = _parentTree[structParents].Count;
        _parentTree[structParents].Add(element.Object);
        var page = element.Page;
        element.Ordered.Add((key, _order++, kids =>
        {
            if (pageObject == page)
            {
                kids.WriteInteger(mcid);
                return;
            }

            kids.WriteDictionary(reference =>
            {
                reference.WriteName("Type");
                reference.WriteName("MCR");
                reference.WriteName("Pg");
                reference.WriteReference(pageObject);
                reference.WriteName("MCID");
                reference.WriteInteger(mcid);
            });
        }));
        return mcid;
    }

    /// <summary>The /StructParent key of an annotation of a tag's element (a link); <see cref="SetTaggedAnnotation"/> names it once written.</summary>
    public int AddTaggedAnnotation(PdfTag tag, int pageObject)
    {
        var element = Tagged(tag, pageObject);
        var key = _nextKey++;
        _annotationKeys[key] = element.Object;
        _taggedAnnotations[key] = element;
        return key;
    }

    /// <summary>Adds the written annotation of <see cref="AddTaggedAnnotation"/> to its element (an object reference, OBJR).</summary>
    public void SetTaggedAnnotation(int key, int annotation, int pageObject)
    {
        if (_taggedAnnotations.Remove(key, out var element))
        {
            element.Ordered.Add((long.MaxValue, _order++, kids => kids.WriteDictionary(reference =>
            {
                reference.WriteName("Type");
                reference.WriteName("OBJR");
                reference.WriteName("Obj");
                reference.WriteReference(annotation);
                reference.WriteName("Pg");
                reference.WriteReference(pageObject);
            })));
        }
    }

    /// <summary>Ends the most recently started element.</summary>
    public void End()
    {
        if (_stack.Count > 1)
        {
            _stack.Pop();
        }
    }

    /// <summary>Whether an image (a <c>Figure</c>) has no alternative text, which PDF/UA forbids.</summary>
    public bool HasFigureWithoutAlt => _elements.Values.Any(element => element.Role == "Figure" && string.IsNullOrEmpty(element.Alt));

    /// <summary>Writes structure elements, parent tree and root.</summary>
    public void Write()
    {
        foreach (var element in _elements.Values)
        {
            _file.WriteObject(element.Object, tokens => WriteElement(tokens, element));
        }

        var parentTreeObject = _file.ReserveObject();
        _file.WriteObject(parentTreeObject, tokens => WriteParentTree(tokens));

        _file.WriteObject(_rootObject, tokens => tokens.WriteDictionary(root =>
        {
            root.WriteName("Type");
            root.WriteName("StructTreeRoot");
            root.WriteName("K");
            root.WriteArray(kids => kids.WriteReference(_document.Object));
            root.WriteName("ParentTree");
            root.WriteReference(parentTreeObject);
            root.WriteName("ParentTreeNextKey");
            root.WriteInteger(_nextKey);
        }));
    }

    private static void WriteElement(PdfTokenWriter tokens, Element element)
    {
        tokens.WriteDictionary(dict =>
        {
            dict.WriteName("Type");
            dict.WriteName("StructElem");
            dict.WriteName("S");
            dict.WriteName(element.Role);
            dict.WriteName("P");
            dict.WriteReference(element.Parent);
            if (element.Page > 0)
            {
                dict.WriteName("Pg");
                dict.WriteReference(element.Page);
            }

            if (!string.IsNullOrEmpty(element.Alt))
            {
                dict.WriteName("Alt");
                dict.WriteLiteralString(element.Alt);
            }

            if (element.Scope is { } scope)
            {
                dict.WriteName("A");
                dict.WriteDictionary(attributes =>
                {
                    attributes.WriteName("O");
                    attributes.WriteName("Table");
                    attributes.WriteName("Scope");
                    attributes.WriteName(scope);
                });
            }

            dict.WriteName("K");
            if (element.Ordered.Count > 0)
            {
                dict.WriteArray(kids =>
                {
                    foreach (var kid in element.Ordered.OrderBy(kid => kid.Key).ThenBy(kid => kid.Order))
                    {
                        kid.Write(kids);
                    }

                    foreach (var child in element.Children)
                    {
                        kids.WriteReference(child);
                    }
                });
            }
            else if (element.Reference is { } reference)
            {
                dict.WriteDictionary(k =>
                {
                    k.WriteName("Type");
                    k.WriteName("OBJR");
                    k.WriteName("Obj");
                    k.WriteReference(reference.Annotation);
                    k.WriteName("Pg");
                    k.WriteReference(reference.Page);
                });
            }
            else if (element.Content is { } content)
            {
                void Marked(PdfTokenWriter k)
                {
                    k.WriteName("Type");
                    k.WriteName("MCR");
                    k.WriteName("Pg");
                    k.WriteReference(content.Page);
                    k.WriteName("MCID");
                    k.WriteInteger(content.Mcid);
                }

                if (element.Children.Count == 0)
                {
                    dict.WriteDictionary(Marked);
                }
                else
                {
                    // Content and elements in it (a form field in a table cell or text box): both are kids, or the
                    // elements would be unreachable from the tree.
                    dict.WriteArray(kids =>
                    {
                        kids.WriteDictionary(Marked);
                        foreach (var child in element.Children)
                        {
                            kids.WriteReference(child);
                        }
                    });
                }
            }
            else
            {
                dict.WriteArray(kids =>
                {
                    foreach (var child in element.Children)
                    {
                        kids.WriteReference(child);
                    }
                });
            }
        });
    }

    private void WriteParentTree(PdfTokenWriter tokens)
    {
        tokens.WriteDictionary(dict =>
        {
            dict.WriteName("Nums");
            dict.WriteArray(nums =>
            {
                // The keys in ascending order (a number tree): pages map to arrays, annotations to their element.
                foreach (var key in _parentTree.Keys.Concat(_annotationKeys.Keys).Order())
                {
                    nums.WriteInteger(key);
                    if (_annotationKeys.TryGetValue(key, out var annotation))
                    {
                        nums.WriteReference(annotation);
                        continue;
                    }

                    nums.WriteArray(entry =>
                    {
                        foreach (var element in _parentTree[key])
                        {
                            entry.WriteReference(element);
                        }
                    });
                }
            });
        });
    }
}
