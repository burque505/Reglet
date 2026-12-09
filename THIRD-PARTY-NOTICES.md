# Third-party notices

Reglet is licensed under the MIT License (see `LICENSE`). It contains data derived from the following third-party
sources, used under the terms reproduced here.

## Unicode Character Database (Reglet.Core)

`src/Reglet.Core/BidiData.cs` is generated from the Unicode Character Database (bidirectional classes, paired brackets and mirrored glyphs of Unicode 18.0.0; `DerivedBidiClass.txt`,
`BidiBrackets.txt`, `BidiMirroring.txt`) by `tools/generate-bidi-data.py`; the test suite uses an extract of
`BidiCharacterTest.txt` (Unicode 16.0.0).

```
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

## Adobe Font Metrics for the PDF core 14 fonts (Reglet.Pdf)

`src/Reglet.Pdf/PdfStandardFontMetrics.cs` contains the advance widths of the printable ASCII characters of the
Helvetica, Times and Courier families, taken from Adobe's AFM files for the PDF core 14 fonts (Copyright (c) 1985,
1987, 1989, 1990, 1997 Adobe Systems Incorporated. All Rights Reserved). The AFM files themselves are not distributed;
the widths were copied into a table and are used together with Reglet's own ascender values (a modification).

```
This file and the 14 PostScript(R) AFM files it accompanies may be
used, copied, and distributed for any purpose and without charge,
with or without modification, provided that all copyright notices are
retained; that the AFM files are not distributed without this file;
that all modifications to this file or any of the AFM files are
prominently noted in the modified file(s); and that this paragraph is
not modified. Adobe Systems has no responsibility or obligation to
support the use of the AFM files.
```

## JPEG decoding (Reglet.Imaging)

`src/Reglet.Imaging/JpegDecoder.cs` reimplements the decoding steps libjpeg takes by default (the integer inverse DCT of
`jidctint.c`, the triangle upsampling of `jdsample.c` and the YCbCr tables of `jdcolor.c`), so that pages match what
viewers built on libjpeg-turbo show. This software is based in part on the work of the Independent JPEG Group.

## JBIG2 test files (tests only)

`tests/Reglet.CompatibilityTests/fixtures/jbig2` holds the JBIG2 test files of SerenityOS (`Tests/LibGfx/test-inputs/
jbig2`, as embedded streams) and the image they encode (`bitmap.raw`, from their `bitmap.bmp`). They are used under
the BSD 2-Clause License:

```
Copyright (c) 2018-2026, the SerenityOS developers.
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## OpenJPEG (Reglet.Imaging)

`src/Reglet.Imaging/JpxDecoder.cs` decodes JPEG 2000 as OpenJPEG 2.5.4 (https://github.com/uclouvain/openjpeg) does, so
that pages match what poppler draws: its reconstruction of coded bit-planes, its 9/7 lifting constants and steps, its
step sizes, rounding and tag tree decoding, its rules for codeword segments, progression positions, palettes and
channel definitions follow OpenJPEG's code (`t1.c`, `dwt.c`, `tcd.c`, `tgt.c`, `t2.c`, `pi.c`, `jp2.c`). OpenJPEG is
used under the BSD 2-Clause License:

```
Copyright (c) 2002-2014, Universite catholique de Louvain (UCL), Belgium
Copyright (c) 2002-2014, Professor Benoit Macq
Copyright (c) 2003-2014, Antonin Descampe
Copyright (c) 2003-2009, Francois-Olivier Devaux
Copyright (c) 2005, Herve Drolon, FreeImage Team
Copyright (c) 2002-2003, Yannick Verschueren
Copyright (c) 2001-2003, David Janssens
Copyright (c) 2011-2012, Centre National d'Etudes Spatiales (CNES), France
Copyright (c) 2012, CS Systemes d'Information, France
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:
1. Redistributions of source code must retain the above copyright
   notice, this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright
   notice, this list of conditions and the following disclaimer in the
   documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS `AS IS'
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED.  IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE
LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
POSSIBILITY OF SUCH DAMAGE.
```

## Adobe Glyph List and font tables (Reglet.Imaging)

`src/Reglet.Imaging/FontEncodings.cs` holds the standard encodings of PDF simple fonts, the CFF standard strings, the
Macintosh glyph order of TrueType `post` tables and the Unicode values of their glyph names from the Adobe Glyph List.
The tables were generated from the data files of fontTools (https://github.com/fonttools/fonttools); the glyph names'
Unicode values come from the Adobe Glyph List 2.0 (https://github.com/adobe-type-tools/agl-aglfn).

```
Copyright 2002-2019 Adobe (http://www.adobe.com/).

Redistribution and use in source and binary forms, with or
without modification, are permitted provided that the
following conditions are met:

Redistributions of source code must retain the above
copyright notice, this list of conditions and the following
disclaimer.

Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following
disclaimer in the documentation and/or other materials
provided with the distribution.

Neither the name of Adobe nor the names of its contributors
may be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND
CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR
CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT
NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION)
HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR
OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

fontTools:

```
MIT License

Copyright (c) 2017 Just van Rossum

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Hyphenation patterns (Reglet.Hyphenation)

The optional package `Reglet.Hyphenation` contains TeX hyphenation patterns of the `hyph-utf8` project. Their
authors and licences are listed in `src/Reglet.Hyphenation/THIRD-PARTY-NOTICES.md`, which ships inside that package.

## Office Open XML schemas (Reglet.Validation)

`src/Reglet.Validation/Schemas/` contains, unmodified, the XML schemas of ECMA-376 Office Open XML File Formats, 5th
edition: the Transitional schemas of part 4 (December 2016,
https://ecma-international.org/publications-and-standards/standards/ecma-376/) and the content-types and relationships
schemas of part 2 (December 2021). Reglet.Validation embeds them to check documents against the standard. They are
used under Ecma International's default copyright notice
(https://ecma-international.org/policies/by-ipr/ecma-text-copyright-policy/):

```
COPYRIGHT NOTICE
© Ecma International

By obtaining and/or copying this work, you (the licensee) agree that you have read, understood, and will comply with
the following terms and conditions.

This document may be copied, published and distributed to others, and certain derivative works of it may be prepared,
copied, published, and distributed, in whole or in part, provided that the above copyright notice and this Copyright
License and Disclaimer are included on all such copies and derivative works. The only derivative works that are
permissible under this Copyright License and Disclaimer are: (i) works which incorporate all or portion of this
document for the purpose of providing commentary or explanation (such as an annotated version of the document), (ii)
works which incorporate all or portion of this document for the purpose of incorporating features that provide
accessibility, (iii) translations of this document into languages other than English and into different formats and
(iv) works by making use of this specification in standard conformant products by implementing (e.g. by copy and paste
wholly or partly) the functionality therein.

However, the content of this document itself may not be modified in any way, including by removing the copyright
notice or references to Ecma International, except as required to translate it into languages other than English or
into a different format.

The official version of an Ecma International document is the English language version on the Ecma International
website. In the event of discrepancies between a translated version and the official version, the official version
shall govern.

The limited permissions granted above are perpetual and will not be revoked by Ecma International or its successors or
assigns.

This document and the information contained herein is provided on an "AS IS" basis and ECMA INTERNATIONAL DISCLAIMS ALL
WARRANTIES, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTY THAT THE USE OF THE INFORMATION HEREIN WILL
NOT INFRINGE ANY OWNERSHIP RIGHTS OR ANY IMPLIED WARRANTIES OF MERCHANTABILITY OR FITNESS FOR A PARTICULAR PURPOSE.
```

## OpenDocument schemas (Reglet.Validation)

`src/Reglet.Validation/Schemas/` also contains, unmodified, the RELAX NG schemas of the OASIS Standards Open Document
Format for Office Applications (OpenDocument) Version 1.3 (27 April 2021) and Version 1.4 (6 October 2025): the
document schema and the manifest schema of each (https://docs.oasis-open.org/office/OpenDocument/). Reglet.Validation
embeds them to check ODF documents. They are used under the OASIS copyright notice:

```
Copyright (c) OASIS Open 2021, 2025. All Rights Reserved.

All capitalized terms in the following text have the meanings assigned to them in the OASIS Intellectual Property
Rights Policy (the "OASIS IPR Policy"). The full Policy may be found at the OASIS website.

This document and translations of it may be copied and furnished to others, and derivative works that comment on or
otherwise explain it or assist in its implementation may be prepared, copied, published, and distributed, in whole or
in part, without restriction of any kind, provided that the above copyright notice and this section are included on
all such copies and derivative works. However, this document itself may not be modified in any way, including by
removing the copyright notice or references to OASIS, except as needed for the purpose of developing any document or
deliverable produced by an OASIS Technical Committee (in which case the rules applicable to copyrights, as set forth
in the OASIS IPR Policy, must be followed) or as required to translate it into languages other than English.

The limited permissions granted above are perpetual and will not be revoked by OASIS or its successors or assigns.

This document and the information contained herein is provided on an "AS IS" basis and OASIS DISCLAIMS ALL
WARRANTIES, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTY THAT THE USE OF THE INFORMATION HEREIN WILL
NOT INFRINGE ANY OWNERSHIP RIGHTS OR ANY IMPLIED WARRANTIES OF MERCHANTABILITY OR FITNESS FOR A PARTICULAR PURPOSE.
```
