# Changelog

Release notes, newest first. [BACKLOG.md](BACKLOG.md) has the measurements behind each
line; [ROADMAP.md](ROADMAP.md) has what comes next.

## Unreleased

**Added**

- **Native AOT and trimming.** Everything but the viewer (`Majorsilence.Crystal.UI`) is marked
  AOT-compatible, and `crystalcli` publishes as one native program with
  `dotnet publish -p:PublishAot=true` (#39). Over the public corpus the native build writes the
  same RDL, PDF, CSV, Excel and RTF as the normal runtime. The compiler still warns about
  reflection in packages this one uses. `crystalcli` from NuGet is the same `dotnet tool` as before.

**Changed**

- **Moves to Majorsilence.Reporting 27.0.0-alpha.25**, and with it to SkiaSharp 4.159.0 and
  HarfBuzzSharp 15.0.0.100. The viewer moves to Majorsilence.Forms 26.13.1 and Avalonia 12.2.2. An
  application that names an older version of one of these itself has to move it too. Reports print
  as before, but for small differences in charts and cross-tabs.

**Fixed**

- **Bold words in a bold text object with plain ones are drawn at the bold size.** 10pt Arial draws
  at 8.75pt in bold and 8.95pt upright. Bold words were drawn at the upright size where the object
  itself is set to bold too, 2.3% wide, with the rest of the line pushed to the right.
- **A time inside a text object prints as the time its field is set to.** A sale notice's "at {Sale
  Date}", set to show the time alone, prints "at 9:07 am", and "Printed: {Print Time}" the clock its
  records hold. They printed the machine's date and time, as only the date record of a field inside a
  text was read. The time, the order of the two and what stands between them are now read as they
  are for a field on its own.
- **A format formula's If with no Else gives 0 where its test fails**, as Crystal's does. With a
  Currency Symbol Type of `if OnFirstRecord then crFloatingCurrencySymbol` the amounts after the
  first print without the symbol, "203.50"; they printed "203.5". The branch was a constant's name,
  which was not taken for a number, so it had no value and the engine dropped the format. Page
  numbers, record numbers and the font and line style constants in such a branch give 0 too, and
  OnFirstRecord False.

## v0.9.1

**Fixed**

- **A report's tables are listed in Crystal's order.** `ReportEngine.Analyze`, and so a caller
  that pushes a table by its number, has them in the order of the Crystal runtime's
  `Database.Tables`, which is by the id each has in the file. They came in the order the file
  stores them, another order in about a quarter of the reports on several tables and in most of
  those exactly the reverse.

- **The records of several tables come in Crystal's order.** Joined from `TableData`, those of the
  table the links start from change slowest and those of the tables no link reaches fastest;
  without links it is the first table the report uses a field of. They nested in the order the
  file stores the tables, so a report with several rows in more than one unlinked table printed
  them in another order.

- **A variable declared as a number is turned into text as a number.** `ToText(owed)` prints
  "2,294.00" where the formula says `NumberVar owed` or, in Basic syntax, `Dim owed As Number`. It
  printed "2294".

- **Totals of totals kept in shared variables print in the report footer.** A formula in the group
  footer adds the group's total to a variable ("all = all + {@Total}") and one in the report footer
  shows it, and in Basic syntax may set it back to 0 after. A register's row of totals printed
  blank. So did a list with a line for each group, and a formula that keeps the sum of two totals
  in a variable of its own.

- **A group in original order starts again where its value comes back, on several unlinked tables
  too.** With two rows in a table no link joins, a form for each customer printed once with its
  amounts doubled, where Crystal prints one for each row and customer.
- **Groups and records inside a group in original order are sorted.** Each instance of the group
  sorts its own. They printed in the order the records came, which Crystal does only where a formula
  gives the group its order and Convert Database NULL Values to Default is off.
- **A group's sort direction formula may turn on a parameter.** `if {?As Entered} then
  crOriginalOrder else crDescendingOrder` sorts by the value the report is rendered with. The
  direction stored with the group was used.

- **A section whose subreports are all blank takes no room.** With Suppress Blank Section, and
  Suppress Blank Subreport on what it holds, Crystal leaves the section out on each record the
  subreports have no records for. Its height stayed, and a work order that fits on a page ran to two.
- **A blank subreport prints no report header or footer.** With Suppress Blank Subreport its
  headings printed over an empty frame.

- **A report footer that does not fit goes to the next page by itself.** An empty one too: Crystal
  prints a last page with nothing but the page header, and ours was a page short. In a report
  without groups the last record went along to the next page; it stays where it fits.
- **New Page Before on a group starts no page after the last group.** The report footer printed on a
  page of its own instead of under that group.

## v0.9.0

**Added**

- **A subreport that reads several tables takes one table for each.**
  `RuntimeOverrides.SubreportTableData` maps a subreport's name to its tables by name, and the
  engine joins them with the subreport's own links, as `TableData` is joined for the main
  report. A subreport took only one table its caller had joined already, so a receipt whose
  card slip reads the payment, its wording and the copies to print could not be rendered from
  the tables Crystal takes. `SubreportData` works as before.
- `ReportEngine.Analyze` gives a subreport's placed object name beside its report's name
  (`SubreportAnalysis.ObjectName`); overrides accept either.

**Changed**

- **Majorsilence.Reporting 27.0.0-alpha.24**, which the fixes below that name an engine
  release need.

**Fixed**

- **Dashed lines print with Crystal's dashes.** Crystal's come every 16pt, 12pt long on a border
  and 11pt on a hairline, and those of a bottom border are counted from its right end. A tax
  bill's tear-off line printed with 6pt dashes every 9pt, counted from the left. Needs
  Majorsilence.Reporting 27.0.0-alpha.24, which reads DashPattern.

- **A group header that repeats on each page is not printed above the rest of its group's footer.**
  On a page the group's own footer starts, Crystal prints the footer alone: a bill's last total
  that did not fit under its charges. The bill's whole heading printed again above it. Needs
  Majorsilence.Reporting 27.0.0-alpha.24, which reads RepeatGroupHeaderAboveFooter.

- **A group header longer than a page is no longer asked to repeat.** Crystal prints such a
  header's sections where they fit and the rest on the next page. A repeated header is printed
  whole, so a bill's charges ran down over its page footer. Needs
  Majorsilence.Reporting 27.0.0-alpha.24, which pages a header's rows from the top of a page.

- **A column an old formula names in a table the report no longer has prints its data.** Such
  a report is one moved to another table with a formula left behind that still names the old
  one. From several tables' data (`TableData`), its columns were looked for under the old
  table's name and printed empty, or 0.00 for an amount, where Crystal prints the values of
  the table that has them.
- **A template designed on a .NET DataSet keeps its tables and links.** Such a file records
  each table's name a second time, which was read as the wrong field and dropped the table:
  the report then had no table list and no links, and its tables' rows were all combined
  with one another.

- **A slash in a date's picture prints as a slash, as in Crystal.** `ToText({date}, "MM/dd/yyyy")`
  printed the machine's own date separator, so a tax bill's charges were dated 03-11-2024 on a
  Canadian machine where Crystal prints 03/11/2024.

- **The Avalonia viewer no longer warns that it cannot connect to a data source.** It ran each
  report once before its data was pushed, and the toolbar showed the failed connections as
  warnings on a report that had printed in full. The report now has its data before the viewer
  runs it, and one with no parameters to ask for shows no Run Report button.

- **"Page N of M" counts from the page after a section that resets the page number, as
  Crystal counts.** Reset Page Number After starts the count again on the page after the one
  the section ends on, whether or not a page break follows it. Bills whose header resets
  printed "Page 1 of 4" on page 1 where Crystal prints "Page 1 of 1", and a bill running onto a
  second page numbered itself from its first page; work orders whose first footer section
  resets read "Page 1 of 2" on each order's first page, and a receipt whose cover resets
  numbered the receipts after the cover from 2. Needs Majorsilence.Reporting 27.0.0-alpha.23, which reads
  ResetPageNumberAfter.

- **The last group, kept together, starts the next page when the report footer under it does
  not fit, as in Crystal.** Crystal's Keep Group Together counts the report footers after the
  report's last group, up to the first that holds a subreport, in the room the group needs: a
  list of orders kept by vendor prints its last vendor on page 2 with the grand total and the
  account summary below it. The last vendor stayed on page 1 and only the summary moved. Needs
  Majorsilence.Reporting 27.0.0-alpha.23, which reads KeepLastGroupWithFooter.

- **A box with rounded corners drawn from one section into the next keeps them, as in Crystal.**
  The grey panel under a meter bill's totals, across two sections of its group footer, printed
  with square corners: it was drawn in a piece for each section. Across sections that print once
  at one height it is now one box.

- **A box or upright line that ends in a footer at the foot of the page reaches it, as in
  Crystal.** An invoice's column rules, from its headings to totals set to print at the bottom of
  the page, stopped under the last record and started again in the totals, with nothing in the
  space between. A permit's frame, from its one record into the page footer, closed above the
  footer. Where the page puts both ends at a known height, the shape is drawn as long as that.

- **A formula that reads a running total with nothing in it yet prints nothing, as in Crystal.**
  A sum whose formula has picked no record is null, and so is `{#Taxes} + {#Interest}`, which
  printed 0.00. With Convert Other NULL Values to Default on, both are still 0.

- **What a section with Keep Together off carries to the next page starts at the top there.** Crystal
  starts the page with the object that did not fit, at its top. The space above that object went
  with it: a receipt's rules printed 120 twips low on every page after the first.

- **A text formula named in a comment no longer prints 0.** A formula that opens with
  "//{@Name} to be placed in the group footer:" was taken as one the report divides by, and one
  Crystal prints empty printed as 0: a certificate printed a paragraph that is suppressed while its
  serial number is empty, with a 0 for the number.

- **An empty report footer above one that prints takes its height, as in Crystal.** A listing's
  grand total printed straight under the last group's total, a line above where Crystal prints it.

- **A page footer suppressed by its box takes no room at the foot of the page, whatever it holds.**
  One with a page number in it was written with the number hidden and still took its height, so a
  listing printed a record less on each page than Crystal does.

- **A section longer than a page goes on to the next page where Crystal cuts it.** Crystal prints
  what fits, cuts above the first object that would cross the page's end, and starts the next
  page with it. Such a section was printed whole on its page, so a form's signature line or a
  licence's conditions ran down into the page footer or off the paper. A section with a
  subreport or with Keep Together off, and a text with Keep Object Together off that crosses the
  page's end, are left as they were.

- **A picture covers the lines it crosses, as in Crystal.** Crystal draws a section's lines before
  its pictures: a thick rule under a letter's full-page picture printed over it. A line across a
  watermark whose ground is clear stays as it was.

- **A text typed with a final Enter in another colour prints in its own, as in Crystal.** The
  empty last paragraph's colour was taken for the text's: a grey address set up a letter's edge
  printed black.

- **A section's colour reaches from margin to margin, as in Crystal.** It stopped at the edges of
  the section's table: a list's black heading band ended where its last column's white heading
  began, and a statement's shaded rows short of the page's edge.

- **Tabs typed where a line ends start the next one, as in Crystal.** Crystal ends a line before
  a tab whose stop is past the box's edge, and the tab sets the next line's first word in. The
  engine dropped tabs at a line's end, so the second lines of a notice's numbered paragraphs
  printed at the left edge, not under the text above them.

- **A line in more than one font prints each run in its own, in a box one line tall too.** Such
  a box's text was written in one font, its last run's: a letterhead's motto in 36pt capitals
  and a script printed all in the script. The fonts also stand on one baseline, as low as the
  deepest of them needs. A line with a field in it, or wider than its box, is still in one font.

- **A field's lines are as far apart as its own line spacing sets them, as in Crystal.** Only a
  text object's spacing was read: a letter's address set at one and a quarter printed at
  single spacing, each line higher than Crystal's than the one before it.

- **Text turned on its side prints up or down the page, as in Crystal.** An object's text
  rotation, 90 or 270 degrees, was not read: a table's title set up its left side was broken
  across the narrow width of its box, a letter to a line, its last letters cut off. The lines of
  a letterhead set up the page's edge stand side by side, each in its own font.

- **An object set to the middle or the bottom of its box prints there, as in Crystal.** Crystal
  stands the object's lines in the box as a block, half or all of the room left above them, an
  empty line that ends the text among them, and starts lines taller than the box at its top.
  The setting was not read, so a letterhead beside its crest, the headings in a bill's boxes
  and the totals under a rule printed at the top of theirs, up to a line high.

- **A field that is in a text twice prints each time in the format it has there, as in Crystal.**
  A letter "for the year 2024" that ends "by June 30, 2,024.00" has one parameter set two ways;
  both printed in the last one's format.

- **A field's name typed into a text in braces prints as it was typed, as in Crystal.** A letter
  with "{@Pay By}" typed into its text, rather than the field put there, printed the formula's
  value; Crystal prints the braces and the name.

- **An amount worked out inside ToText prints with two decimals and its thousands grouped, as in
  Crystal.** `ToText({T.Balance} + Sum({T.Interest}, {T.Id}) + {@Later})` printed "-1234567.25",
  and a round amount "-98760", where Crystal prints "-1,234,567.25" and "-98,760.00". Sums of
  columns alone were already right; formulas, parameters and summaries in them now count too.

- **A subscript that counts back from the end of a text, or whose ends are the wrong way round,
  takes the characters Crystal takes.** Of "abcde", `[1 to -1]` is all of it, `[-3 to -2]` "cd",
  `[-1]` "e" and `[4 to 2]` "bcd". A cheque's amount in words cut at " and ",
  `{@Words}[1 to InStr({@Words}, " and ") - 1]`, asks for `[1 to -1]` where there is no " and " in
  it, and the whole amount printed blank. Where Crystal stops with an error, at position 0 or
  one before the first character, the subscript gives no text and the rest prints.

- **A text column cut at a place the formula works out keeps its text.**
  `Left({T.Name}, Len({T.Name}) - 1)` printed "0", or nothing: the subtraction made the column
  read as a number. Only a column the arithmetic is done on is now read as one.

- **A formula, parameter or running total whose name holds a full stop prints, as in Crystal.**
  Only a column is named with its table, "Orders.Amount"; the stop in a formula named "No. of
  Units" is part of its name. Placed on a report, it was read as the column " of Units" of a table
  "@No" and left out, so a code listing's column printed blank. The same went for one grouped on,
  summed, charted, passed to a subreport or, for a parameter, printed in a text. A column whose own
  name holds a stop is now found by a formula too.

- **A formula in Basic syntax that gives its value and then gives it again under a condition
  prints the last value given, as Crystal does.** `formula = ""` followed by an `If` that assigns
  "EXPENSES" or "INCOME" was read as one expression, its second assignment as a comparison, and
  a budget's headings printed "False". One that added to its own value (`formula = formula + "..."`)
  printed nothing.

- **A section with Keep Together off prints what fits at the foot of the page.** Crystal cuts such
  a section at one height, above any object the foot of the page would go through, and carries
  only what is below the cut to the next page. The section was one row and moved whole: an
  invoice printed its headings on page 1 and all of its charges on page 2. A group or details
  section placed object by object is now a row for each piece it can be cut into.

- **Paragraphs in a field interpreted as html print as Crystal prints them.** Crystal drops a
  paragraph that holds only a space and sets one with text on lines of its own, with no blank
  line before or after it. A statement's address joined with empty paragraphs printed down the
  page with a blank line under each part, where Crystal prints it on one line.

- **A time whose format holds its own AM and PM, such as " am" and " pm", prints them as Crystal
  does.** Crystal prints the designators a time's format holds, case and spaces kept:
  "11:00 am". A format with any but "AM" and "PM" was dropped, so a timesheet's dates and
  times printed their dates alone.

- **Text in a half-point size of Verdana, Tahoma, Calibri, Times New Roman or Courier New in a
  report set for no printer is as far apart as Crystal sets it.** Crystal sets each line at the
  font's own height on the screen at that size, as at every size measured. A size between two
  measured ones took the nearer one's height scaled, up to a pixel off: an empty 7.5pt Verdana
  line above a closing message set every line under it nearly a point low.

- **A pair beside a full stop or a comma prints at its letters' own widths, as in Crystal.**
  Crystal closes up "Te" and "To" on a line but not "F." or "r,", and the engine kerned them
  all, so the rest of a line after such a pair printed a few pixels left of Crystal's: a
  letterhead's fax number after "F.", a phone number after "St.,". Needs
  Majorsilence.Reporting 27.0.0-alpha.22, which reads UnkernedCharacters.

- **A picture prints beneath what is listed after it in its section, as in Crystal.** Crystal
  draws a section's objects in the order they are listed, so a watermark placed first lies under
  a letterhead and a logo it crosses. It printed over them, and its white ground hid the
  letterhead's last lines and most of the logo.

- **Lines in Arial Black, Cambria, Impact and Gabriola in a report set for no printer are as far
  apart as Crystal sets them.** Crystal sets a text object's lines at the font's own height on
  the screen, and only some families' heights were held, so these kept the engine's: a title in
  Arial Black 18 over a certificate's lines in 10pt printed 10 points high and stood on the line
  under it, and form letters in Gabriola ran their lines closer than Crystal's.

- **A blank section set to Suppress Blank Section takes no room, whatever its suppress
  formula says.** Crystal never prints a section so set whose every object is suppressed
  outright; a formula can only hide it more. Sections with a suppress formula were left to the
  formula, and an invoice's totals printed 15 points lower than Crystal's under an empty
  subtotal section.

- **A formula reading a variable nothing fills prints the rest of its text, as in Crystal.**
  A string variable that no formula Crystal evaluates writes is empty wherever it is read, as
  when the formulas that fill it are placed nowhere. Taken as reading an earlier evaluation's
  value, such a formula printed nothing: a final bill's total lines and their amounts were
  missing.

- **Text under an empty first line prints where Crystal prints it.** Crystal sets an empty
  first paragraph in its own font, as it does an empty paragraph further down. Its run holds
  no text, so it was dropped, and the empty line took the font of the text below it: an
  invoice's closing message, typed in 10pt under an empty line in 7.5pt, printed 3.5 points
  lower than Crystal's.

- **A bar chart set for a printer prints its frame and group axis title where Crystal prints
  them.** Crystal lays such a chart out again from its text rather than keeping the frame its
  template saved for the screen: the frame starts just below the title, the group axis title
  sits at the chart's foot and the frame ends above the group labels. The frame stood where the
  template put it, up to 14 points low at the top and 3 points high at the bottom, so every grid
  line was out of place.

- **A box with rounded corners drawn from a subreport's header into its records ends where
  Crystal ends it.** Drawn whole to keep its corners, it was given the height it was designed
  with, which is not where it ends: a work order's contact list's frame closed 3 points below
  Crystal's, past the end of the subreport, and moved the rest of the page down. It is now as
  tall as the sections it crosses make it, down to where it ends in the first record.

## v0.8.0

**Changed**

- **Majorsilence.Reporting 27.0.0-alpha.21**, which the fixes below that name an engine
  release need.

**Fixed**

- **A bar chart's group labels print half way between the chart's frame and the group axis
  title, as in Crystal.** They printed hard under the frame, about 3 points higher. Needs
  Majorsilence.Reporting 27.0.0-alpha.21, which sets category labels in the room above a
  placed axis title.

- **Words in Gabriola print at the size Crystal prints them.** Crystal draws a font at the em
  that fills its cell, which for Gabriola, whose letters reach far above and below its em, is
  little more than half the point size: a letterhead's motto in Gabriola 36 printed nearly
  twice as wide as Crystal's. Its measures are now held with those of the other fonts every
  Windows has.

- **Bold and italic words in a letter print as wide as Crystal prints them.** Crystal draws
  each run at the size GDI gives its own weight and slant, as it does a bold field: Arial Bold
  12 at a 10.5pt em against 10.75pt upright. A letter written as html drew its bold words at the
  upright size, 2.4% wider, so a notice's bold line ran an eighth of an inch past Crystal's, and
  its lines were measured so too.

- **A grown subreport's bottom border is drawn where Crystal draws it.** Crystal draws a 1pt
  border from 1pt to 2pt below what the subreport prints, and ends the section 2pt below it.
  The border printed half a point lower, centred where the section ends, which on a nearly
  empty cover page was most of what differed from Crystal's. The section still ends where
  Crystal's does.

- **A text object set to Suppress If Duplicated in the details prints on the first record
  only.** Crystal keeps the flag for a text object in the object's own header record, not in
  the format record a field keeps it in, so it was not read, and a heading set beside the first
  line of a list printed beside every line. As for a field, it prints again at the start of
  each group.

- **A bar chart's value labels stand flush right against the axis, as Crystal sets them.** The
  engine centred each in the room the widest takes, so 0, 40 and 80 stood a digit or two away
  from the axis, under the middle of 280. A chart with a second value axis keeps its labels
  centred: the engine draws both axes' labels in one style.

- **A subreport that reads no table is as tall as its sections, its Details printed once.**
  Crystal makes one pass over such a subreport and prints every section at its height though it
  holds nothing, and the subreport's object, with its frame, grows to hold them. A framed summary
  whose sections all hold nothing printed no taller than its object, so the one under it started
  1.2in higher than Crystal's, and one whose report header prints the date left out the room of
  its Details and its empty report footers.

- **A bill whose group header resets the page number prints "Page 1 of 1" on each one-page
  bill, as Crystal does.** Reset Page Number After was taken from a group's footer only. Set on
  the header, Crystal starts the numbering again after each header, and a bill a page read
  "Page 1 of 4" to "Page 4 of 4". It now resets on the group's page break, as a footer's
  does, and as for a footer a suppressed header resets nothing.

- **An invoice whose footer area resets the page number numbers each invoice's pages from 1, as
  Crystal does.** Reset Page Number After can be set on a whole area as well as on one of its
  sections, and an invoice's group footer area sets it there, with New Page After, on none of
  its sections. Only a section's own setting was read, so the invoices were numbered through
  the report: "Page 1 of 8" where Crystal prints "Page 1 of 2", and "Page 3 of 4" where it
  prints "Page 1 of 1".

- **An address built in the details and emptied on each page prints for the first record of a
  group that shares no page with another.** A formula in the page header empties the variable
  and one in the details adds the record's address lines to it, so Crystal prints the lines of
  every record on the page so far. Which records share a page is not known when the report is
  converted, so the address printed nothing. Where each record has a page of its own, or where
  the sections from one group's last record to the next one's first are taller than a page, an
  invoice with a half-page header for one, the variable is known to be empty there, and the
  record's own lines now print. The group's other records still print nothing.

- **A letter with words in bold, or justified, breaks its lines where Crystal breaks them,
  whatever its values.** These are written as html, and the lines after a value broke where a
  guess at its length had them. The engine now breaks them once it has the values, by the width
  in whole pixels Crystal gives each character, in each run's own font. Majorsilence.Reporting 27.0.0-alpha.20
  breaks html text so, and also draws such text with the font's pair kerning and spreads a
  justified line by its spaces, so that two after a sentence are twice as wide as one.

- **The spaces on both sides of an empty value print in a letter with words in bold.** Such a
  letter is written as html, which prints spaces in a row as one. "the {Item} order"
  with no item has two spaces together in Crystal, and printed one, so everything after it on
  the line was a space to the left, and the line could hold a word more.

- **A record whose Details area is set to Keep Together prints on one page, with its
  subreports.** Crystal moves a record of several sections whole where it runs past the foot
  of the page, and with a group's first record the group's header. Only each section's own
  Keep Together was read, so such a record was split where its sections fit. The table's
  `KeepDetailRowsTogether` is now true there, and Majorsilence.Reporting 27.0.0-alpha.20
  moves the rows by what they grow to.

- **Nothing prints in the page's margins.** Crystal cuts what reaches past them at their edge,
  on all four sides: a title rule or a shaded band laid out for a wider page ends at the right
  margin. The engine ran it on to the edge of the paper. The report's `Custom` now asks for
  the cut (`ClipToMargins`), which Majorsilence.Reporting 27.0.0-alpha.20 makes.

- **A chart's title and axis titles are where its template places them**, each centred on its
  area (objects 0x07DC, 0x07F8 and 0x07F9), as Crystal centres them. The title was about six
  points too high. This needs Majorsilence.Reporting 27.0.0-alpha.20.

- **A bar chart with two value axes has both, and a chart coloured by its groups is.** Crystal
  reads the last series of such a chart on an axis of its own at the right
  (`ChartObject.TwoValueAxes`); ours read every series on one, so that a small series was too
  low to see. And where the template gives the colours to the groups (`ColorsByGroup`, record
  0x07F4), every bar of a group is in its colour and the legend lists the groups; ours
  coloured and listed the series. Both need Majorsilence.Reporting 27.0.0-alpha.20.

- **A chart's frames and grid lines are as thin as Crystal draws them for a printer.** In a
  report set for a printer they are about 0.36pt wide; ours were 0.75pt, the width they have in
  a report set for No Printer.

- **A bar chart's bars are as wide as Crystal draws them, without an outline, and in depth
  where the chart is.** Crystal's bars share 88% of their group's width, each with a gap of
  7.5% of its share, and have no outline in the current template; ours filled the group and
  were outlined in black. A chart with the depth effect (`ChartObject.DepthEffect`) now has
  bars with a side and a top before a wall that carries the grid lines; it was drawn flat.
  The RDL says so in the chart's `PointWidth`, `PointGap` and `ThreeDProperties`, which need
  Majorsilence.Reporting 27.0.0-alpha.20.

- **A subreport that does not fit on the page moves without what is above it in its section.**
  Where a section kept together fits the page at its own height and a subreport in it then
  grows past the foot of the page, Crystal leaves the fields above the subreport where they
  are and starts the next page with the subreport. The whole section moved, an invoice's
  subtotal with the list of taxes below it. This needs Majorsilence.Reporting
  27.0.0-alpha.20 or later; an earlier one still moves the section.

- **Text in a font that is not installed prints in the font Windows puts in its place.** The
  report records each font's kind, and Crystal prints a missing roman face in Times New Roman,
  a fixed-pitch one in Courier New and any other in Arial. Here the render engine drew them all
  in its default font, spaced and sized as if the font's measures were unknown, so a letter in
  Elephant broke its lines elsewhere and a cheque's number line printed too large. A face whose
  name starts with "@" (set for lines running down the page) prints in Malgun Gothic. A font
  that is installed, or registered with the engine, is used as before.

- **A group named by a formula prints the formula in newer reports too.** The group's own
  record says which formula names it (Use a Formula as Group Name), and only older reports'
  "Group #1 Name" formulas were known: a listing headed its groups with the bare date the group is
  on where Crystal prints a caption and the period's name.

- **A running total that has added no record yet prints nothing where Convert Other NULL
  Values to Default is off.** Crystal has no total until the first record is added, and a null
  prints nothing; with the option on it prints 0. Here it printed 0.00 either way, all down the
  ageing columns of a list.

- **A details section of no height that holds only a line takes no room.** Crystal prints
  nothing of it. Here it printed as a row a tenth of an inch tall or more under each record,
  and a work order's lines drew further and further down the page than Crystal's.

- **A line or box drawn from a page or report header down to a later section prints through
  everything between the two.** Crystal rules a form's columns from its headings to its last
  record, however many records, groups and headers there are. Here the shape printed at its
  drawn height, the one record of the design, and the rest of the form had no rules. Each
  section between the ends now draws its own part, and one ending in a page footer reaches it.
  A record that such a line crosses is kept on one page, as Crystal moves it whole.

- **A label, picture or total in a group's band that has no column under it prints where it is
  placed.** Crystal prints every object of a group header or footer at its own place. Here an
  object that no detail column lines up with was put in the next empty cell of the band's row,
  or in rows of its own below it, so a register's count and its caption printed a column
  or two away and every row after it lower down. Such a band is now written as one area with
  each object at its place, as a second header or footer section of the group is.

- **Text in more than one size stands where Crystal sets it.** Crystal draws each line's
  baseline its own font's ascent below the line's top. A text object with a 14pt title, an
  empty 10pt line and paragraphs in 11pt had its first line placed by the font most of the
  text is in, and the lines after a change of font by the first one's, so a letter printed
  2 to 3pt high. The first line is now placed by its own font, and the line before a change
  of font makes up the difference. A box that may not grow also counts its lines at the
  pitch most of them are set at; counted at the title's, a letter lost its last line.

- **A subreport is as tall as Crystal makes it where its details are empty.** Crystal prints
  a Details section for every record though it holds nothing, and draws a subreport's bottom
  border below all it prints: an address printed as a receipt's cover, over twelve records of
  an empty 0.15in Details, is underlined 1.84in below the address. The section was left out
  of a subreport without groups, and the line drawn just under the address.
- **A section whose suppress formula was commented out takes its room.** A formula that is
  nothing but comments decides nothing, and the section's Suppress box does, as for an
  object. An empty Details with one took no height, where Crystal keeps it for every record,
  so a receipt's totals printed too high. A box that ends just below the details is not
  closed under each record either.

- **A subreport whose blank report footer starts a page prints on pages of its own.** Crystal
  honours New Page Before on a subreport's report footer that holds nothing, so long as the
  footer is not suppressed: the subreport starts the next page instead of following on, and
  the blank footer takes the page after it. An aged summary of two parts printed on one page
  where Crystal prints three.

- **The footers after a suppressed footer set to Print at Bottom of Page print at the foot of
  the page, as in Crystal.** Crystal goes down to the foot of the page for such a footer though
  it prints nothing itself, and the footers after it in its area follow. An invoice whose first
  group footer is suppressed printed its totals and remittance slip straight under the last
  line, half an inch above Crystal's: a suppressed footer is not written out, and its setting
  was lost with it. The first footer to print after it now asks for the foot of the page in its
  place.

- **A report on a printer's A4 page prints as low as Crystal prints it.** Crystal lays a page
  out in its printer's dots, and A4 is 7,014 of them long at 600 an inch, 4 twips short of the
  paper's 297mm. The fraction of a point in the page's length sets where everything on it
  starts, so with the paper's own length the whole page printed a fifth of a point high. A
  report set for No Printer, or keeping a page of its own, has the length it had.

## v0.7.0

**Changed**

- **Majorsilence.Reporting 27.0.0-alpha.18**, which the fixes below that name an engine
  release need.

**Fixed**

- **A field's lines break at the words Crystal breaks them at, whatever its value.** Crystal
  measures a line in whole pixels of the device it formats for, each character's width
  hinted and each pair kerned (but one with a full stop or comma): of four names and
  addresses in Arial 8pt, 662 to 664 pixels long, two fit a field 663 pixels wide and two
  wrap their last word. A field's value is not known when the report is converted, and the
  room it was given for the font's average hinting could not tell them apart, so a listing's
  rows moved up or down from there on. The RDL now carries those widths (`LineBreakFont` in
  the report's `Custom`) and each growing text's width in pixels (`LineBreaks` in its
  textbox's), and the engine breaks the lines by them. Reporting reads them from
  27.0.0-alpha.18; an earlier one breaks the lines by the average as before.
- **A field that wraps to a second line is drawn as low as Crystal draws it.** Crystal
  places a field of more than one line as it places a text object, about a point lower in
  Arial 8pt than a field of one. Only a formula writing its own line break was placed so;
  the engine now does it for any value it breaks (`Drop` in `LineBreaks`).

- **A double border is two lines where Crystal draws them.** Crystal draws a double edge as
  two of the object's lines a line's width apart, the inner where a single edge has its one.
  The converter wrote a double edge as wide as one line, and the engine drew one, so a total's
  double rule printed single. The edge is now as wide as the two lines and their gap, and
  that much further out, which the engine draws as two lines from 27.0.0-alpha.18; an edge
  whose style a formula gives is so only where the formula makes it double.

- **A pie chart is drawn where its template places it, at the size Crystal gives it, and
  tilted as Crystal tilts it.** Crystal lays a pie out in the chart template's plot frame,
  84.5% of the frame's lesser side, ended short of the legend where the legend reaches into
  it, and a pie drawn in depth is an ellipse flattened by the template's tilt over a side in
  the slices' colours darkened, its first slice starting at the top. The template's tilt,
  start angle and thickness are now read (record 0x17AE, `ChartObject.PieView`) and written
  as the chart's `ThreeDProperties`, with its frame as the plot area's `Bounds`. Such a pie
  was drawn as a flat circle filling the whole chart, its first slice at three o'clock,
  each slice outlined in black.

- **A date and time on the machine's formats prints as Crystal prints it**: the machine's short
  date, the separator in the field's record and Crystal's clock, "2024-06-19  12:00:00PM". It
  printed .NET's "2024-06-19 12:00:00 PM". The parser reads what follows the date as
  `ObjectFormat.FormatAfterMachineDate`.

- **A time prints a space before an hour of one digit, as Crystal prints it**: " 3:00:00PM"
  under "10:00:00AM", so that the minutes line up. It shows where the time is aligned left or
  centred, and is for the 12-hour clock without a leading zero, the machine's clock included.

- **A subreport's border is outside its bounds, as in Crystal.** Crystal draws it where it
  draws a field's, its outer edge 2pt out; it was drawn on the bounds. What the subreport
  prints stays where it was.

- **A number with no currency symbol prints a space in from its box's edge when it is aligned
  left, as in Crystal.** Crystal prints a space before such a number, and half of it shows
  when the number is centred. The number was set against the edge.

- **A box or upright line from a group's header to its footer runs down every record of the
  group, as Crystal draws it.** A list's frame or column rules were drawn once, in the header,
  at their height in the designer, so they stopped after a record or two or ran on past the
  group. Each section they cross now draws its piece, and the piece in a record that grows
  grows with it.

- **A currency symbol set to print once on a page stands by the first amount alone, as in
  Crystal.** One Currency Symbol Per Page was not read, so a trial balance printed "$" on every
  line of a column that has it on the first. It is by the first amount of the report, or of each
  group that starts a page; on the later pages of a list that runs on, RDL cannot say it again.

- **A field with nothing to print paints no background, as in Crystal.** Its border was already
  left out where its value is empty; its background was not, so a work order printed grey boxes
  behind a parameter left empty. In a table row both are now left out, where only a field placed
  freely had its border left out. A text object's background is painted whatever its text.

- **A box or upright line that ends in a section with nothing else in it is drawn to its end,
  as in Crystal.** A title panel drawn from one page header into the next, an empty one, had no
  bottom edge and stopped short: the part of a shape in each section it crosses is drawn with
  that section, and a section with no objects of its own was not written out.

- **A box's drop shadow is in its line's colour, and a box drawn across sections has one, as
  in Crystal.** The shadow is the box moved 60 twips right and down. It was drawn black, from
  a frame set outside the box's bounds, as a framed field's is, and a box that crosses several
  sections had none. A framed label's shadow in the second section of a page header or footer
  was drawn as if in the first; it stays with the label.

- **A letter's paragraph at the left keeps its ragged edge among justified ones, as Crystal
  prints it.** Each paragraph of a text object has its own alignment. One at the left in a
  justified box was spread to both edges with the rest, and a justified one under a heading
  at the left was not spread; a paragraph longer than a line is now set in its own
  alignment.

- **A letter's lines break where Crystal breaks them, around fields and in more than one
  font.** The text before a paragraph's first field, and all of a text in several fonts or
  with indents, is now broken as Crystal breaks it, each run measured in GDI's hinted widths
  in its own font and each paragraph in what its indents leave of the width; such text had
  its room from the font's average width, and a word that stayed on the line above moved all
  that followed by a line. The room also suits the text after a field, for values of several
  lengths. Where no single room makes every break, because the engine's widths order two
  lines the other way round, the next line's first words are joined by no-break spaces so
  that they go down together, or, where that line is the last and too short for it, a line
  break is written in.

- **A line with a word ending in "Y." or "y," breaks where Crystal breaks it.** Crystal closes
  kerned pairs up when it measures a line, but not a pair with a full stop or a comma in it.
  Those were closed up too, and a notice in capitals kept a word on a line that Crystal ends
  before it, a pixel or two over the width.

- **An address block typed loosely prints, as Crystal prints it.** A formula that assigns in
  an `if` at the end of a value
  (`a := {T.Name} + Chr(13) + if {T.Street} <> "" then a := a + {T.Street}`, the `;` before
  the `if` left off), or that declares a variable with `=` where `:=` was meant, was given up
  and printed nothing. In Crystal an assignment is an expression with the value it assigns,
  and the first gives the name with the street below it; the second compares, and the
  comparison is dropped.

- **A formula that joins two line breaks prints, as Crystal prints it.** `Chr(10) + Chr(10)`
  is a blank line in Crystal. The engine's `Chr` gives a single character and its `+` adds
  two of those as numbers, which failed, so an enrollment form's name, address and telephone
  number all printed nothing. Two such calls are now joined with `&`.

- **A report footer set to New Page After ends its page where another footer follows it, as
  Crystal prints it.** Crystal prints an import listing's grand total at the end of its
  records and the subreports of the next report footers on a page of their own. The option is
  on by default in the last footer, where it changes nothing, and was ignored in the others.

- **A formula that writes a line break prints once for each run of records when Suppress If
  Duplicated is set, as Crystal prints it.** Such a formula's value is printed without its
  last line break, and the expression that does the trimming was not recognised as a field
  to compare with the record before: a bill list's customer, two lines on one record of
  three, printed on every record.

- **A fixed currency symbol prints near the left of its box, as Crystal prints it.** Crystal
  prints such a number as its symbol, as many spaces as the box has room for, and the number,
  so the symbols of a column line up apart from their numbers; the converter printed it
  against the number, as a floating one. The spaces are counted in the widths the printer's
  text is measured in. A symbol or symbol type given by a formula, and a symbol after its
  number, print as before.

- **A box's lines are drawn inside its bounds, and a line down the page to the right of its
  place, as Crystal draws them.** Crystal's line has its outer edge on the box's bounds, and
  an upright line its left edge at its Left, where the engine centres a line on the edge it is
  given: every side of a box with a 1pt line stood half a point outside Crystal's, and the
  fill of a rounded box with it. The item is now written half the line's width in, as a line
  across the page already was. A box with a fill and no line still fills its bounds.

- **A chart by one table's column charts that table's where another has one of its name.**
  A listing grouped by one table's branch drew its two charts by the other's. A chart's
  levels and its value now read the table the chart names, or that of the group it charts.
  `ChartObject.CategoryTables` and `ChartObject.SeriesTable` give it.

- **A report whose fields all name a table it does not list converts.** A report moved to
  another table can keep the first one's name in its fields. None of its tables then counted
  as read, and conversion failed building the query with `ArgumentOutOfRangeException`. Its
  tables are now all kept, as they are for a report that reads none.

- **A column prints its own table's value where two tables have one of its name.** A DataSet
  field was made for the first table's column, and for another's only where a group or a
  formula read it. A field placed on the page, one in a text object, a summary, a running
  total, a sort, a subreport's link and a section's or an object's condition read the first
  table's: a freight manifest headed by region, country, province, city, facility, carrier
  and service level printed the shipment mode's name for each. Each now reads the table it
  names. `FieldObject.TableName` and `RunningTotalField.SummarizedTableName` give that table.
  Data is given as before: table by table, or joined with columns named "Table.Column", and a
  joined table with one column of the name still gives it to both.

- **A formula named like a column a subreport is linked on prints its own value.** A formula
  that shares a column's name keeps it and the column goes by another, except where a
  subreport was linked on that name, where the column kept it and the formula printed the
  bare column: an account check headed by the account's number and name printed the number
  alone, and a letterhead the sender's name without its address. A link reads the column or the
  formula it names, so the two are kept apart there too.

- **Fields of one name print their own values, as Crystal prints them.** Crystal tells a
  formula, a running total and a column of one name apart by the marker, and two formulas by
  any character that differs ("Line Text" and "line_text"), but the RDL holds one field per
  name. The running total took a formula's name, so a summary whose formula adds interest to
  the running total of its name printed the total without it; a column took a running
  total's, so the total printed the record's own value; and the second of two formulas
  printed the first. Each now has a field of its own, and everything that names it reads
  that one. The RDL of a report without such names is unchanged.

- **A report whose printer settings ask for 300 or 1200 dpi sets its lines at that
  resolution, as Crystal does.** Crystal takes the pitch of a printer-bound report's lines,
  and a text object's first baseline, from the font's metrics in the printer's pixels, so
  they change with the print quality the report stores: Arial 10's lines are 11.5pt apart at
  300 dpi and 11.4 at 600. The converter always took them at 600, and a letter that asks for
  300 dpi drifted up the page, 7 pixels of a 300-dpi page over 17 lines, and a list whose
  rows grow with their text by as much for every line. A field that prints a single line
  keeps its baseline, which is the same at any resolution.

- **A list built record by record in a variable and printed in the details grows down the
  records, as Crystal prints it.** A formula placed in the details that adds each record's
  line to a string variable ("x := x + {T.Desc} + chr(10)"), emptied in the group header,
  prints the group's lines so far: the n-th record prints n lines. It is now the lines joined
  over the group's records so far (`Join(RunningValue(line, Aggregate, group), "")`, which
  needs Majorsilence.Reporting with RunningValue's Aggregate); before, each record printed
  nothing, or 0. With no reset the list runs on through the report, as it does in Crystal.

- **A chart set to show its values prints them centred in each bar, as Crystal prints
  them.** What a chart prints at each data point (nothing, its label, its value or both) is
  a byte of the chart's definition, and the values' number format the byte after it; neither
  was read, so a usage chart's bars stood without their amounts. A chart that shows values
  now gives each data point a label in the chart's format (1,121.50), in the value axis
  labels' type, centred in the bar (DataLabel Position Center, from Majorsilence Reporting
  with centred column labels). A pie's labels and values are not drawn yet.

- **A total kept in a variable and added up in an inner group's footers prints, as Crystal
  prints it.** A summary sets a Shared variable to 0 in a period's header, adds running
  totals that start again with each inner group in that group's footer, and shows the
  variable in the period's footer in a formula that only reads it. Neither running totals
  added in a footer nor a formula that only reads were followed, so the period totals printed
  nothing where Crystal prints them. They are now the running sum, over the period, of what
  each record adds to those running totals. A period broken over a page under a repeated
  header prints its whole total, where Crystal prints what was added after the break.

- **Text is measured with the font's pair kerning, and on a printer in GDI's hinted widths,
  as Crystal measures it.** Crystal moves kerned pairs ("To", "AV", " A") together when it
  measures a line, both where it breaks a text object's lines and which characters a text
  set on one line keeps; on a printer it measures in GDI's hinted advances at the
  printer's resolution: at 600 dpi Arial 8pt's W is 66 pixels against a design width of 63.
  The converter measured without kerning, and on a printer in design widths, so a one-line
  label could lose a character Crystal prints (or keep one it drops) and a line could break
  a word away from Crystal's.
  A report set for a printer now has the room for its text worked out from the text itself,
  as one set for no printer has, where it came from the font's average width; and one whose
  printer settings ask for 300 or 1200 dpi is measured at that, not at 600
  (`ReportDefinition.PrinterResolution`). The fonts' kerning pairs (Arial, Times New Roman,
  Verdana) and Arial's hinted advances up to 300 pixels to the em are now in the
  converter's tables, read from GDI.

- **A report set to Suppress Printing If No Records prints nothing without records, as
  Crystal prints it.** The Crystal runtime exports such a report with no rows as one blank
  page, without its report header, page header or page footer. The option was acted on for
  subreports only, and a main report so set printed its headers and the pass Crystal makes
  over the sections of a report without the option.

- **An empty page header or subreport report footer set to Suppress Blank Section takes its
  height, as Crystal prints it.** A section with no objects has nothing to be blank, and the
  Crystal runtime prints it at its height with the option on as with it off. An empty page
  header so set, beside one that holds the page's heading, and an empty report footer so set
  at the end of a subreport took no room.

- **A Print Time on the machine's formats prints the machine's clock, as Crystal prints
  it.** An object set to the machine's formats (the flag in its common format record) prints
  the time in the machine's clock whatever its own time record holds: the Crystal runtime
  prints "3:12:12PM" for a listing's Print Time whose record asks for a 24-hour clock, which
  printed "15:12:12". Off the machine's formats the record is read as before.

- **A text field that may not grow prints only the lines of its own height in a detail row
  another field grows, as Crystal prints it.** Crystal keeps such a box at the height it was
  drawn when a growing object makes its section taller, and prints the lines that fit there.
  A table cell's textbox is as tall as its row, so a list's fixed amount column, its value
  two lines, printed both beside a description that grew to three, where Crystal prints the
  first. Such a field is now placed in its cell at its own bounds, in a Rectangle.

- **A Details section printed once starts and ends its page as it asks, as Crystal prints it.**
  A report that reads no table prints each Details section once, as a band in the body, and
  those bands ignored New Page Before and New Page After: a form's later sections, each set to
  start a page, printed under the first on page one.

- **An empty line opened by a bold line break is a bold line, as Crystal sets it.** Crystal
  sets each line at the pitch of the tallest style on it, and an empty paragraph takes the style
  of the line break that opens it. Empty lines under bold headings were set at the upright
  pitch, and in a text for the screen in 11pt Arial each pulled the text below 0.8pt higher.

- **A report header that does not fit under the one above it prints whole on the next page,
  as Crystal prints it.** Crystal keeps a section together by default. A report header written
  free-form in the body had each of its objects moved on only when that object did not fit
  itself, so a form's logo and title printed at the foot of the page above it and its lines on
  the next. Such a header is now a table of its own whose band is kept together.


- **A subreport set to Suppress Printing If No Records prints nothing without records, as
  Crystal prints it.** The option is read from byte 46 of the margins record
  (`ReportDefinition.SuppressIfNoRecords`). Such a subreport made the pass over its sections
  Crystal makes for others, and a register left 47pt of room under each employee the
  subreport had no records for, where Crystal leaves only the subreport object's height.


- **A subreport with no records prints a section suppressed on a field, as Crystal prints
  it.** In the pass Crystal makes over a subreport with no records, a suppress formula that
  reads a field reads null, and null does not suppress. This held only for a subreport set
  to Suppress Blank Subreport; others hid the section, and a register printed each employee
  after one without records 12pt higher than Crystal.


- **An empty group section set to Suppress Blank Section takes its height, as Crystal
  prints it.** A section with no objects is not blank to Crystal: the runtime prints an
  empty 2.8pt group header set so under every task, where we wrote no row and every task
  printed 2.8pt higher, the difference adding up down the page. It is now a row of its
  height, hidden where its suppress formula says.


- **A subreport ends with the room of an empty report footer above a suppressed one, as
  Crystal prints it.** The empty report footers a subreport ends with were counted from the
  last back, and a last footer suppressed by its box stopped the count: a subreport ending
  in an empty 100-twip footer and a suppressed one lost the 100 twips, and every block
  below it printed that much higher, the difference adding up down the page. A footer that
  never prints no longer ends the count.

- **A report whose record selection turns every record away prints its fields' defaults, as
  Crystal prints them, where it converts database nulls.** With records read and none
  selected, Crystal's pass over the group sections and Details is over one record that holds
  each field's default, where that record passes the selection itself: a number prints 0, a
  string nothing, a formula what it makes of those ("0.0000"), a sum 0 and a count 1, and a
  section suppressed where a sum is 0 does not print. That pass printed every field and
  formula on the data blank, left out its summaries and printed such a section. With the
  option off, or a selection the defaults fail too, it prints as before.

- **A text set on one line prints the characters Crystal prints, aligned as Crystal aligns
  them.** Crystal lays a text that may not grow, in a box one line tall, out in the widths it
  measures lines with, keeps each character that starts within the box and drops the rest
  whole, and only then aligns what it kept: a right-aligned bold label "Account # :" in a box
  42pt wide prints "Account #" against the box's right edge. The engine draws a smaller em
  than Crystal measures with, so it fitted the whole label and printed it shifted left by the
  colon. The converter now writes the text Crystal keeps.

- **A chart whose subtype takes two bytes keeps its legend, gridlines and titles, and a
  sorted chart charts its values in order, as Crystal draws them.** A chart's definition
  stores its subtype in one byte, or in two when it is 128 or more (a dual-axis bar chart's
  is 1000, a Gantt chart's 130); it was always read as one, so the title and everything
  after it were looked for a byte early and the whole definition was dropped: such a chart
  printed with no legend, no gridlines, no axis title and a plain title. A dual-axis bar
  chart is now drawn as its single-axis subtype. And a chart level of the chart's own "on
  change of" in ascending or descending order is now sorted on its values, numbers as
  numbers: the engine, left to itself, put the months 11, 15, 3 and the series in the order
  their records came.

- **A report left with a group that names no field prints without it, as Crystal prints it.**
  A group whose condition field was taken away is still stored, with its header and footer
  areas, but Crystal lists neither the group nor its areas and prints none of their sections.
  The group was dropped and its sections kept, and with no group to put them in they were
  written into the table's header and footer: an invoice Crystal prints as a blank page
  printed in full. The group's areas are now left out with it.

- **A group named by a formula prints the formula's value as its name, as Crystal prints
  it.** Crystal's Use a Formula as Group Name keeps the formula as "Group #N Name", and the
  parser dropped every formula named "Group #N ...", taking them all for internal ones. The
  group's name printed the group's own value instead, and a formula reading the name read
  that value: a header named "" printed the group's code, and the footers suppressed for an
  empty name printed under every group. The formula is now kept and the group's name reads it.

- **A group's caption over details that print only a subreport prints whole, where it is
  placed, and a line in a report footer prints, as Crystal prints them.** A group header's
  caption went into the table's first cell; with nothing but a subreport in the details
  there are no detail columns to place it by, so the cell was an even share of the page and
  the caption was cut to its first words and drawn at the table's edge. Such a header is now
  written free-form, each object where it is placed. A report footer's line or box was
  dropped where the details are a table, whose footer row joins only the footer's text: a
  subreport listing a customer's orders lost the rule closing each list, and its room. Such
  a footer is now a free-form row of the table's footer.

- **A database field and a formula of the same name in the details each keep their own
  format.** The column for `{T.Rate}` took the format of the `{@Rate}` object beside it, so a
  rate printed with five decimals in Crystal printed as a bare number.

- **An address built in a Shared variable whose reset is placed nowhere prints, as Crystal
  prints it.** A formula that empties the variable ("Addr = """) but sits in no section and
  is used by no other formula never runs in Crystal, so the formula building the address is
  in effect its only writer and starts from "". It was counted as a second writer that could
  not be followed, and the address printed nothing: a notice's property address was blank
  and the section suppressed when the address is empty never printed. Each later group
  prints its own lines alone (Crystal prints the earlier groups' lines first, which is not
  expressed).

- **An on-demand subreport's caption grows its section, as Crystal prints it.** Crystal
  prints the caption whole however short the subreport object is drawn, and the section
  grows to hold it. The caption's box was written at the object's own height, so a 12pt
  caption drawn a few twips tall left its detail at its designed height and ran into the
  lines below, every line after it out of place. The caption's place is now at least one
  line of its caption tall.

- **A report asking its printer for a custom sheet larger than Legal prints on Legal, as
  Crystal prints it.** A custom size in the printer settings is a request to the printer,
  which feeds no more than its largest sheet; Crystal lays the report out on the sheet it
  gets and cuts what lies beyond its edge. A budget comparison asking for a 19 by 8.5 inch
  landscape sheet was printed on a page 19 inches wide, every column in a different place
  on the page from Crystal's 14-inch one. A custom size is now held to Legal, 8.5 by 14
  inches; a named paper and a page the report keeps as its own are not.

- **A group header's sections print one by one across a page break, as Crystal prints
  them.** Crystal prints each section of a group header where it fits and moves only the
  first that does not fit to the next page, so a run of notices starts the next notice's
  return stub at the foot of the page. Each section is a table row, and the engine moved all
  of a group header's rows to the next page together, leaving the foot of the page blank.
  Tables with groups now ask the engine (`<Custom><KeepGroupHeaderRowsTogether>`) to place
  them row by row; an engine that does not read it prints as before.

- **Details formatted with multiple columns, Across then Down, print side by side, a line of
  cells at a time, as Crystal prints them.** Across then Down had no RDL form, so each detail
  was printed one to a row down the left edge: a sheet of three-across labels filled only its
  first column, on three times as many pages. The converter now writes the body's columns
  for Across then Down as for Down then Across, and asks the engine to fill each line of
  columns before stepping down (the report's `ColumnDirection`, from Majorsilence Reporting
  with Across then Down body columns). Across then Down with no cell height is still printed
  one to a line across the page, as Crystal prints it.

- **A chart is drawn in Crystal's colours.** Crystal draws a chart's series, a pie's
  slices, or the bars of a chart coloured by category in the colours its template lists,
  in order: steel blue, orange, green, red-orange and on. They were read from the template
  but not written, so the engine drew its own palette, pure blue, red and green. The
  chart's palette is now the engine's Custom palette with the template's colours listed
  (CustomPaletteColors, from Majorsilence Reporting 27.0.0-alpha.16). A fill the template
  gives a pattern, which Crystal draws as a hatch, is not drawn in its colour alone, so the
  list stops before it; a chart whose first fill has one keeps the engine's palette.

- **A chart whose "on change of" is in original order charts the records as they come, as
  Crystal does.** Crystal starts a category wherever the value changes from one record to
  the next, so a chart of monthly readings on change of month and year, both in original
  order, sets the years end to end along the axis, each month a category of its own in each
  year, and lists the years in the legend in the order they first appear. It was drawn as
  if both were sorted: twelve months across the axis, every year's line over the same
  twelve. A chart level's order is read now, with its sort order formula ("Use a Formula
  as Group Sort Order"), and a level in original order breaks and sorts on its place among
  the records, which the renderer numbers. That holds for a chart in a report whose records
  come as its one table has them, in a group's header or footer too.

  The formula editor opens on a template that lists the three constants in a comment, the
  last with a note on its line: `crOriginalOrder //(not a valid cross-tab group sort order)`.
  A formula made by taking the comment marks off the front of that line is the constant and
  its note, and was not read as a constant; a report group with such a formula was sorted
  by the direction stored with it. It is read as the constant now, for a group and for a
  chart.

- **A string built in a Shared variable that nothing resets prints the first time it runs,
  as Crystal prints it.** An address assembled line by line ("Addr = Addr + line + Chr(10)")
  in a header formula that is the only one writing the variable reads it before writing it.
  With no reset elsewhere to say what it held, the converter gave up and the address printed
  nothing, along with the lines of every block written the same way. The variable holds ""
  until something writes it, so the formula now starts from "" outside the details: exact
  for the first group. Crystal never empties it, so later groups print the earlier groups'
  lines before their own, which is not expressed.

- **A number formula whose body is all comments prints 0 where Convert Other NULL Values to
  Default is on, as Crystal prints it.** Such a formula is null, and the option makes a number's
  null 0, so the runtime prints 0.00 on every record. It was written as an empty string and
  printed nothing; with the option off it still does, as Crystal does.

- **A field suppressed by its own formula in a report with several Details sections is left
  out, and a blank Details section with it, as Crystal prints them.** Each Details section
  is a row of the table, and its cells ignored their fields' suppress formulas, so amounts a
  parameter suppresses printed on every record. Suppress Blank Section also took a section
  as blank only when all its fields were empty text: a line of names set to Suppress If
  Duplicated, beside amounts suppressed by formula, took its height on every record where
  Crystal prints it on a group's first record alone. A field now counts as printing nothing
  where its suppress formula or, in the details, Suppress If Duplicated hides it.

- **New Page After N Visible Records breaks across groups whose headers print, as Crystal
  breaks it.** Crystal counts the records across group boundaries and, where the record
  after every Nth opens a group, starts the new page with that group's header. The converter
  left the break out of any report whose group headers print: a half-page invoice of four
  lines a page ran its lines down the page. The break now goes before such a record, or
  before the group it opens.

- **A group's New Page After formula with a summary that names no group breaks only where
  the formula is true, as Crystal breaks it.** Count({x}) with no group is the whole
  report's count, the same on every record. The converter could not hold the summary in the
  break's condition and broke after every group; it now reads it over the report's data.

- **Details in columns, Down then Across, start every column level with the first, as Crystal
  prints them.** The body's later columns started at the top of the page's body, so on the
  first page of a sheet of labels the second column started above the first, by the height
  of the report and page headers over the details. The report now asks the engine
  (`<Custom><ColumnsStartLevel>`) to start each column where the first column's details start
  on the page; an engine that does not read it prints as before.

- **A band's object wider than the table cell it would fill prints where it is placed, as
  Crystal prints it.** Where the details' objects overlap or share a left edge, as in
  details set on two lines, a group band's objects can't be matched to columns by where
  they stand, and each went into the next free cell in turn: a receipt's address block,
  centred across its own width, was set in the first cell, under half as wide, and centred
  there, an inch left of Crystal's. One wider than its cell now sends the band to free-form
  placement, where every object keeps its own position.

- **A group footer's total that nothing resets runs on from group to group, as Crystal
  prints it.** A Shared number added to in the details and shown in each group's footer,
  with no formula that resets it, starts at 0 and carries into the next group, so Crystal
  prints the total of the records so far. The converter took such a total only with a reset
  in the group's header, and the footers of a summary of totals printed nothing. Where the
  report runs once (the main report, or a subreport placed in its report header or footer)
  and nothing outside it writes the variable, the footer is now the running sum, and a
  formula in the same footer that adds such totals up reads what they print.

- **Text set in a printer's device font, "Device Font 10cpi" and the like, prints in Courier
  New, as Crystal prints it.** A device font has no outline on any other machine, and the
  engine drew the text in its default proportional face: a receipt's address block came out
  in Arial, wider or narrower than Crystal's fixed-pitch lines.

- **A section with a suppress formula of its own, in an area with one too, prints only where
  neither formula is true, as Crystal prints it.** The section's formula replaced the area's:
  an invoice's footer area, suppressed by "not OnLastRecord", holds a section per rate that
  hides itself when the rate is blank, and those sections printed under every invoice, where
  Crystal prints them under the last only. The two are now joined; a formula of statements,
  or one in Basic syntax, still keeps the section's own alone.

- **A group header section's own New Page Before or After starts a page between it and the
  next section of the header, as Crystal breaks.** The break was written as the group's,
  between groups, which Crystal never makes before the first: an invoice whose header is a
  dozen sections, the last its supporting details set to start a page, printed the details
  under the invoice on page 1. The break is now a row of no height between the two sections,
  as a footer section's break already was, on every group the first included. A break with
  nothing of the header that can print before it stays the group's break.

- **Details formatted with multiple columns, Across then Down, step down the page a cell's
  height at a time, as Crystal steps them.** Across then Down is still printed one to a row,
  having no RDL form, but each row took only its section's height: a sheet of one-inch labels
  from a section five sixths of an inch tall printed each label a sixth of an inch higher than
  the one before, the fourth across the edge of its label. Each detail now takes the cell's
  height and the vertical gap below it, and a growing field is cut at the cell's foot, as Down
  then Across details already were.

- **A statement's running balance prints, with the closing balance in the account's footer,
  as Crystal prints them.** A balance-forward statement sets a Shared variable to the
  account's opening figure in the account header and adds each inner group's total in that
  group's footer; a third formula in the account footer adds an amount less itself and shows
  the variable, and a summary formula placed nowhere reads the running balance. Crystal
  prints the opening figure plus the amounts so far in each inner footer, and the balance
  after the account's last line in its footer. The third formula adds nothing and the unplaced
  one never runs, but either was enough for the converter to leave the variable alone, and
  the balance column and the closing balance printed nothing.

- **A line chart's lines are as thin as Crystal draws them.** Crystal strokes a line
  chart's lines 0.75 points wide, one screen pixel, as heavy as its grid lines. They were
  drawn at the engine's own width, two pixels, twice as heavy; a series' line is now
  written as the engine's Small line, one pixel.

## v0.6.0

**Added**

- **A project site on GitHub Pages**, from `docs/`: what the library does, a quick start for
  rendering, several tables, converting and the CLI, the packages, the fidelity scores and the
  known limitations. `pages.yml` publishes it when `docs/` changes on main; the repository's
  Pages source has to be set to GitHub Actions once.

- **The viewer ships on nuget.org as `Majorsilence.Crystal.UI`**, with the other packages
  and at their version. It was `Majorsilence.Crystal.UI.Avalonia` and was never packaged,
  so this is its first release under the new name; it is built, tested and packed with the
  main solution now.

- **`ReportEngine.PrepareAsync`**, for a host whose viewer parses the RDL itself: the
  overrides applied, the parameters coerced and the RDL converted as an export does, with a
  `PreparedReport` that pushes the data and subreport data onto the engine report the
  viewer builds.

- **A measurement of what a render costs in memory and time, stage by stage, for large
  pushed data** (#43): an Explicit test, `MemoryMeasurement`, renders made-up rows to PDF
  for four shapes of report (one table, two tables joined, a top N group, a subreport in a
  group header) and records each stage's time, allocations, live and peak heap, working set
  and GC pauses. It never runs with the suite; BACKLOG.md has the first numbers and how to
  rerun it.

**Changed**

- **The viewer shows reports in Majorsilence.Reporting's Majorsilence.Forms viewer**
  (`Majorsilence.Reporting.RdlViewer` 27.0.0-alpha.13 on Majorsilence.Forms 26.11.20,
  hosted in Avalonia), in place of `Majorsilence.Reporting.UI.RdlAvalonia`.
  `RptReportViewer` keeps `SetReportAsync`, `ReloadAsync` and `ReportLoaded`; `CurrentPages`
  is gone, and `PageCount`, `SaveAsAsync`, `Warnings` and `FormsViewer` (the inner
  viewer) are new.

**Fixed**

- **A chart's whole-number labels are grouped in thousands.** Crystal prints a chart's
  group on a whole-number column with thousands separators and no decimals, in the legend
  and along the category axis: a year reads 2,018. Ours printed the bare value, 2018. The
  label is written through `Format`.

- **A legend below a chart is set out as Crystal sets it out.** Crystal sizes a row of
  legend entries from the legend's font: every entry has a cell as wide as the widest label
  needs, holding the series' line with its marker on it and the label a pixel after; the
  frame is a row taller than its rows, and a legend wider than the chart is broken into
  rows that grow upward. Ours gave each entry its own width, a shorter line and the label
  further from it, so the label sat some 3.6 points to the right of Crystal's on a bill's
  usage chart. The legend is written with the engine's `Metrics` set to `Crystal`, in
  place of the padding a row was given, which needs Majorsilence.Reporting
  27.0.0-alpha.15.

- **A chart's frames and grid lines are as heavy as Crystal's.** Crystal draws the frame of
  the plot area, the grid lines and the legend's frame one screen pixel wide, 0.75pt, in
  black. Ours were written half a point wide, which the engine draws as a hairline a third
  of that. They are written at the width the engine draws as one pixel. With
  Majorsilence.Reporting 27.0.0-alpha.15 a legend with more entries than its row holds is
  also drawn in rows, as Crystal draws it, where it ran off the chart.

- **A line chart's points are Crystal's small squares, and a chart's legend sits where
  Crystal draws it.** Crystal marks every series of a line chart with a square half as wide
  as the marker the engine drew, in the series' colour; ours were a large circle for the first
  series, a square for the second and so on. Its legend is centred on the area the chart's
  template gives it, set out in a row when it is below the chart, and framed with room around
  its entries; ours was centred on the chart, always a column, and framed tight. The marker is
  written as the data point's `Marker`, the area as the legend's `Bounds` and the room as its
  padding; all three need Majorsilence.Reporting 27.0.0-alpha.15.

- **A chart's plot area sits where Crystal draws it.** A chart's template places each of
  its parts, the frame of the plot area among them, as a rectangle on the chart. It was not
  read, and the engine gave the plot area all the room the title, labels and legend left:
  a bill's usage chart drew its frame a seventh wider and a third taller than Crystal's,
  so every gridline and point was out of place. The frame's place is read and written as
  the plot area's `Bounds`, which needs Majorsilence.Reporting 27.0.0-alpha.15.

- **A chart's value axis has the scale Crystal gives it.** Crystal picks the axis's ends and
  interval from the data: an interval of 1, 2, 4 or 5 times a power of ten, zero always on
  the axis, and each end the first interval at or beyond the data, so a largest value of 241
  runs 0 to 280 by 40. The engine's own scale took about ten intervals of 1, 2 or 5 (0 to
  260 by 20), so the gridlines, labels and every point sat at other heights. The value axis
  is written with the engine's `Scale` set to `Crystal`, which needs Majorsilence.Reporting
  27.0.0-alpha.15.

- **A 32-bit integer column is read as one.** The field dictionary stores each column's
  type in the Crystal runtime's own numbering, where 0 to 5 are the signed and unsigned 8,
  16 and 32-bit integers. Code 4, the signed 32-bit integer of an identity column, a
  document number or a year, was read as a 32-bit float and typed `Single` in the RDL, a
  type that holds seven digits; the 8-bit codes were read as a Boolean and as text. They
  are read as `Int32` and `Int16`. The runtime gives every column of the corpora the type
  its code names.

- **A table's columns keep their stored type when read through ADO.NET (XML), or through
  DAO with an Access description** ([#47](https://github.com/majorsilence/majorsilence.crystal/issues/47)).
  A field record in the QESession stream holds a second string after the column's name:
  empty through ODBC, OLE DB and JDBC, the column's description through DAO, and the
  column's name (or a .NET type name) through ADO.NET. It was stepped over as five bytes,
  so a non-empty one put the value type in its text and the column came out `String`:
  a DataSet's `Int32` and `Float64` columns, an Access table's `Employee ID`. The string is
  read now. A database field the parser adds for such a column, and a sort field added at
  run time, get the stored type.

- **A box with rounded corners is drawn with them, as Crystal draws it.** A box's Rounding
  is kept in its border record as the width and height of the ellipse each corner is a
  quarter of, and Crystal draws the corner half that width along the top and bottom edges
  and half that height down the sides, up to half the box, where it becomes an ellipse.
  It was not read, so every box printed square: a title's rounded frame, a list's rounded
  heading band, the panels of a bill. The box is written with the engine's `CornerRadius`
  style, which needs Majorsilence.Reporting 27.0.0-alpha.14. A piece of a box drawn across
  sections has an open edge and keeps square corners.

- **A subreport is as tall as Crystal prints it where it ends with an empty report footer.**
  Crystal prints a section that holds nothing at its height unless it is suppressed, and
  the subreport's object grows to hold it: a bill's usage chart, in a 115.2pt group footer
  followed by an empty 30pt report footer, stands in a frame 145.2pt tall. The empty
  footer was left out, and the frame was drawn 20pt short. The empty report footers a
  subreport ends with are now its last row. A footer that is suppressed, by its box, a
  formula or Suppress Blank Section, takes no room, as before.
- **A box is drawn beneath the text, fields and pictures around it, as Crystal draws it.**
  Crystal draws boxes first, whatever their place among their section's objects: text
  listed before a filled box prints over it, and a picture in a section that underlays the
  next one covers that section's boxes. The engine draws items in order of their top, so a
  grey band below an address that grows down into it was drawn over the address's last
  lines, and a bill's grey panels were drawn over the watermark Crystal prints across them.
  Boxes are now written beneath everything else on the page, except in a report where a
  section has a background colour, which is drawn at the ordinary level and would hide them.

- **The viewer shows the data pushed to it, as an export prints it.** It handed the pushed
  table to the engine as given, but the converted report reads table-qualified columns
  (`Customer.Customer ID`), so every row came out empty; it also skipped the top N ranking,
  the typed parameters and the subreport data. It now loads the report through the same
  steps as `ReportEngine`.

- **A paragraph in a report set for no printer breaks its lines where Crystal breaks them.**
  Crystal measures each line in the screen's hinted pixel widths, glyph by glyph, and the
  converter took one average ratio for the font, so a line whose own hinting came out a
  percent wider than the average kept a word Crystal moves to the next line, and every line
  below it, and the signature under a letter, moved down by one. The converter now breaks a
  text object's own text as Crystal does, from a table of the hinted widths, and gives the
  engine the room that makes the same breaks.

- **A number written with a picture of digits, `ToText(x, "####")`, prints as Crystal
  prints it.** Crystal prints the whole part, cut toward zero, against the right of the
  picture, a space for each `#` and a zero for each `0` the digits do not reach, and a minus
  sign first: -1 is "-   1", 0 "   0", 1.6 "   1", and 5 in "#0#" " 05". The engine's
  .NET formatting printed "-1", nothing, "2" and "5", so year labels built this way came
  out short or empty.

- **An object's own Suppress formula hides it in a table, as Crystal leaves it out.** A
  field or text whose formula is true printed anyway where it was written as a cell of the
  details' table: a group header or footer laid out in the details' columns, or the
  details themselves. Only objects placed freely in a section followed the formula, so a
  statement's header totals meant for one level printed on every header line. The cell is
  now hidden where the formula is true, and the row keeps its height, as Crystal keeps the
  object's room.

- **A field prints in the size, weight and rules its Font Size, Font Style and Line Style
  formulas give each record, as Crystal prints it.** The formulas were not read, so a
  statement whose rows carry their own look printed every line at the field's own 8pt,
  regular, unruled, where Crystal prints its headings and totals at the size and in the bold
  the row asks for, rules them above and below, and grows a heading's row to its taller line.
  The four formulas are read from the field's font and border records; the size is written
  as a choice among the em, line pitch and baseline padding worked out for every half point,
  and a one-line field whose size a formula sets may grow.

- **A label or field a group band's own cells do not hold prints at its depth in the band, as
  Crystal prints it.** Such an object was written into a spare cell of the band's row at the
  row's top, so a statement's "Total" and the group's name, drawn 120 twips down the footer,
  printed 6pt above the totals beside them. The cell now sets the object at its own top.

- **A date plus or minus a number prints the date that many days on or back, as Crystal
  prints it.** A formula such as a notice date plus 60 days was written as the date plus the
  number, which the engine cannot add, so the field printed blank; it is now written as
  DateAdd. A date minus a date is still a number of days.

- **A negative amount with a currency symbol puts its sign where Crystal does.** A format
  whose sign goes inside the symbol prints "$-4,258.03" and "$(4,258.03)", one whose sign
  goes outside "-$4,258.03" and "($4,258.03)". The format record's symbol position was read
  the other way round, so every negative with a symbol had its sign on the wrong side of it;
  the runtime prints all four positions with each negative format as now written.

- **A field embedded in a text object prints from the table the text names.** A column two
  tables share, named with its table only inside a text object ("Account: {Listing.Code}"),
  was left without a table, so the field read a column the data does not hold and a letter's
  account number printed empty.

- **Empty paragraphs at the start of a text object print as blank lines, as in Crystal.**
  They were dropped, so a column of names typed after three empty lines printed three lines
  higher than Crystal prints it.

- **A formula that pads a string with a While loop prints what Crystal prints** (#19): a
  time kept as hours and minutes, `while Length(t) < 4 do t := '0' + t`, prints "09:30" for
  930 as the Crystal runtime does. Every loop made a formula give up and print nothing, and
  so did a variable declared inside one branch of an "if", even where it was used only
  there. A loop adding one character until a fixed length now reads as the padding it
  amounts to, and a variable declared in a branch is dropped after it. 39 formulas in 11
  public reports print where they printed nothing; nothing changes in the other corpora.

## v0.5.0

**Fixed**

- **A group footer section's own New Page Before or After breaks the page where Crystal
  does, between that section and its neighbour.** New Page After on one section of a footer
  of several was written as a break after the whole group, and New Page Before on a footer
  section was not written at all. An invoice whose footer breaks after its second section,
  when the next record is another customer's, printed its remittance slip at the foot of the
  invoice's page, where Crystal prints it at the foot of a page of its own; a daily list's
  summary, set to start a page, printed under the list. The break is now a row between the
  two sections, hidden where the break's formula is false; as in Crystal, a suppressed
  section's New Page After still breaks. A formula every section of the footer shares is the
  footer area's, and is the group's break as before, as is a break with nothing that can print
  before it, since Crystal starts no page from an empty one.

- **Formulas compare strings without regard to case, as Crystal does.** With the report
  option "Database Server is Case-Insensitive" on, which it is in nearly every report,
  Crystal takes "i" <> "I" as false, "abc" in ["ABC"] as true and "abc" < "ABC" as false,
  in =, <>, <, >, <=, >=, Like, In and Select Case alike, for literals as well as database
  values. Formulas compared case by case, so a statement whose details formula leaves out
  codes starting with "I" listed the ones starting with "i". Each side of a string
  comparison is now put in upper case where the option is on; the option is read from the
  file, and InStr, Replace and StrComp keep their own default, which heeds case.

- **A text object's border is drawn in its own colour.** Crystal draws the edges of a text
  or field object in the colour the object gives its border. The converter wrote the edges
  with no colour, so the engine drew them black: an invoice template's empty text object,
  ruled underneath in white, which prints nothing in Crystal, drew a second rule across the
  page under the address block.

- **A rule set to extend to the bottom of its section is drawn at the section's bottom.**
  Crystal draws a line across the page whose Extend to Bottom of Section is on at the
  bottom edge of its section, its width below, wherever in the section it was placed. The
  setting, the Int16 that closes the line's drawing header, was not read, and the rule
  printed at its placed position: the rule over an invoice's column headings sat 3.6pt
  above Crystal's. Upright lines and boxes are as before.

- **A total or list kept in a Basic-syntax Shared variable prints in its footer.**
  A summary can total its records in Basic formulas: the details add each record's amount
  to a Shared variable ("If ... Then Total = Total + {T.Amount} End If", ending "formula =
  Total"), and the report footer, or a group footer whose header sets the variable to 0,
  shows it ("formula = Total"). The same formulas in Crystal syntax already printed the
  sum; written in Basic the footer printed nothing. They are now read the same way.

- **A group footer's list prints when another formula reads it.** The formula showing a
  list or total built in a variable was left empty whenever any other formula referred to
  it, as a statement does to put a few closing lines under its list of invoice dates. It
  only reads the variable, so being run there as well changes nothing it prints in the
  footer; it now prints there as the list it shows.

- **A formula named like a column prints the formula, where the column is read too.** A
  formula that shares its name with a database column took the name only where the column
  was read nowhere else; where the column was also placed, grouped or sorted on, named in a
  text object or totalled by a running total, the column kept it and every "@" reference
  printed the column: a group headed "Region: " + its region printed the region alone.
  Crystal prints each where it is placed. The column now goes by another name there too,
  and its own reads use that name. A subreport link, a database picture, a chart or a
  cross-tab still leave the name to the column.

- **An amount inside a text prints the currency symbol Crystal prints with it.** A field
  set in a text keeps two number formats, one for Crystal's Currency type and one for its
  Number type, as a field on its own does. A Number column was taken for a Currency one,
  because the field list's code for Number was read as Currency, and printed with the
  Currency format: a letter's amount printed "305.50" where Crystal prints "$305.50". A
  Currency parameter was taken for a Number one and lost its "$" the same way. Each now
  takes the format of its own type.

- **A formula reads the column of the table it names.** Where two tables have a column of
  the same name and the report's field dictionary lists the name once, a formula naming the
  other table's column read the listed table's: a customer's address printed the town's
  province in place of the customer's. The column gets a field of its own for the table the
  formula names, as a group on such a column already did.

- **A report selected on a Boolean column prints only the records it selects.** A
  selection formula is written as a filter only when it holds a comparison, so that a bare
  parameter does not filter every record away. One that is a Boolean column alone,
  "{Region.Active}", or Not one, was dropped as well, and a listing of the active regions
  printed the inactive ones too.

- **A backslash in a formula's text prints as itself.** Crystal strings have no escapes:
  "\" is one backslash, as in the separator a location path is joined with. The formula
  grammar read it as an escape, so "\" ran on into the rest of the formula, which then
  printed nothing, and "\\" became one backslash.

- **An address built line by line from a stored procedure's fields prints.** Each "if"
  that only appends to the value adds its line once, but a field named "{Proc;1.Column}"
  was read as ending a statement at its semicolon, so each such "if" wrote the whole value
  on both of its paths. Seven lines passed the length a formula is reduced to, and a
  listing's owner names and addresses printed nothing.

- **Each table's column prints where several tables share its name.** The field dictionary
  lists such a column once for each table it is read from, by column only. A reference that
  named a table gave it to the first field of that name, and nothing when that field had
  another table already, so the other table's field kept none and read nothing. Each
  reference now gives its table to a field of the column still without one: a formula's, a
  group's, and a section's or an object's formula, such as a suppress condition comparing
  two tables' codes. A payroll listing grouped on one table's code printed one group where
  Crystal prints one per record.
- **ToText of a number written out, or of arithmetic, prints two decimals.** `ToText(0)`
  printed "0" where Crystal prints "0.00", and `ToText({T.Amount} * -1)` "-790" for
  "-790.00": only a column, formula or parameter typed as a number was given Crystal's two
  decimals and grouped thousands. A literal, and + - * / over numbers and numeric columns,
  now is too.
- **A list a formula adds to inside an `if` prints its lines.** A report can build a list
  in a variable as its records print, add to it in the details and show it in the group
  footer. The footer printed nothing where the details formula declared the variable inside
  the branch that adds to it ("if ... then StringVar list := list + ..."), or added to it in
  each branch of an if / else if. A tax bill's levy lines, built that way, were missing.
  Each record now adds the piece of the branch it takes.
- **Rows keep Crystal's pitch down the page, on Majorsilence.Reporting 27.0.0-alpha.13.**
  The engine took a growing box's height up to a whole pixel and kept every size to the
  hundredth of a millimetre, so a row of four 9.25pt lines came out 37.5pt and a 12pt row
  11.99pt: each record of a list sat a fraction of a point further from where Crystal
  prints it than the one before. alpha.13 measures a growing box as its lines at the pitch
  and reads a size as it is written. The padding this converter gave up to allow for the
  old measure is no longer taken, and a rule's place is written as it is. Measured against
  Crystal's renders with this and the rule change below, the reports average 91.3 where
  they averaged 88.0: about 1,230 rise by more than a point and 42 fall, seven of them by
  three or more, and those at 95 or above go from 645 to 1,175.
- **A rule across the page is drawn where Crystal draws it, its width below its place.**
  Crystal draws a horizontal line with its top edge at the line's position and its width
  under that; the engine centres a line on its position, so every rule sat half its width
  too high: half a point for the usual 1pt rule under a heading or above a total. A
  horizontal line is now set half its width down. Upright lines and boxes are as before.
- **A report that reads no table prints its report footer once, under its Details.** Such a
  report prints its Details once and its report footer after them. Where its page footer
  held a subreport, the footer's text was written a second time, as a row of the table that
  holds the subreport, and a list's "Grand Total" printed twice. A subreport that reads no
  table had its report footer set at its top, over its report header; it is now under the
  subreport's Details, as the main report's is.
- **A subreport in a page footer prints what the footer holds, with page numbers of its own.**
  A page footer has its room at the foot of the page and no more: Crystal prints as much of a
  subreport there as fits and drops the rest, and the subreport's PageNumber and
  TotalPageCount are its own, both 1. Written in the body, a receipt copy with more lines
  than its footer takes carried its totals on to a page of their own, and the lines it prints
  "on the last page" were set against the whole document's page count. The subreport is now
  marked to print its first page only (`FirstPageOnly`, honoured by Reporting engines that
  have it and ignored by earlier ones), and its page number and count are written as 1.
- **A table only an unplaced formula names is not read.** Crystal does not evaluate a formula
  that is placed nowhere, so a table that only such a formula takes a field from is not in
  its query. The table counted as read because the report declares the field, and a receipt
  whose one record sat beside a twelve-row table named only by a leftover letterhead formula
  printed that record twelve times. A table is now read when a link joins it or when
  something the report prints, groups, sorts or selects by reads a field of it, directly or
  through the formulas it uses.
- **A table the report reads nothing from is left out of its records.** Crystal reads the
  tables its fields come from and the ones a link joins. A table no link reaches was
  cross-joined whether or not the report read a field of it, so a receipt with one record
  and an unused table of twelve rows printed its record twelve times. Such a table is now
  left out of the joined rows and of the query; one whose fields the report reads is
  cross-joined as before.
- **A report header with New Page After is a cover page.** Crystal prints such a header alone
  on the first page and starts the report on the next. The header was placed above the
  table, where it had no row to break the page at, and the report ran on under it. It is now
  a row of the table's header, which breaks the page after it, and a table header that holds
  only report headers no longer repeats on later pages: a header that repeats breaks no
  page, and a report header prints once. Measured against Crystal's renders: a receipt with
  a cover page rises by 47 points, and the corpus goes from 87.74 to 87.77.
- **A line with bold words is set at the bold pitch.** Crystal sets each line of a text at
  the pitch of the tallest style on it. In 11pt Arial for the screen a line is 17 pixels
  upright and 18 bold, and a tender form's lines with bold words were set at the upright
  pitch, so the form crept up the page a line at a time. A bold or italic run whose style
  has the taller pitch now carries its own line height, and a box that may not grow leaves
  room for such lines while printing Crystal's count of them. Measured against Crystal's
  renders together with the two changes below: 38 reports rise - two tender forms by 23
  and 17 points, a payment plan's information sheet by 21, utility reminders by 8 to 14 and
  a tender notice by 11 - and 12 lists fall by 0.5 to 0.6. The corpus goes from 87.65 to
  87.74.
- **An empty paragraph is a line in its own font.** Crystal sets an empty paragraph's line in
  the font of the line break that opens it, and it was written in the text's own: a notice's
  two empty lines in 8pt under paragraphs in 12pt were each a 12pt line, and the heading
  after them printed 7pt lower than Crystal's. A run in another font or size is also set at
  the spacing of its own paragraph, not the text's. Measured together with the changes
  next to it.
- **A paragraph's line spacing is read whatever its record's sixteenth byte holds.** The
  spacing was read only where data[16] of the paragraph record is 1, as in every paragraph of
  the probe it was found from. A tender notice's paragraphs with 2 to 5 there hold 1.0 and
  1.1 as their neighbours do, and Crystal spaces them so; its paragraphs at 1.1 were set at
  single. Measured together with the two changes above it.
- **Each paragraph of a text keeps its own line spacing.** Crystal spaces each paragraph of
  a text object on its own, and the spacing was read only from the first: a tender notice's
  title at single spacing over its paragraphs at 1.1 set them all at single, 1.4pt a line
  closer than Crystal's and a line short by the foot of the page. Paragraphs spaced apart
  from the text are now written as paragraphs of their own, each with its line height. A
  paragraph whose spacing is not read is spaced as the text is. Measured against Crystal's
  renders, on an engine where a span keeps its paragraph's style, the notice rises by 37
  points and a permit list by 3; a tender form falls by 8, its lines with bold text being
  set closer than Crystal's, which its single-spaced lines had been making up for. The
  corpus goes from 87.63 to 87.65.
- **A group section that starts left of the first detail column keeps its place.** When a
  report's first detail object is text and its first field is further right, the table gets
  a lead column for whatever is drawn left of that field. A group section's objects were
  put into the data columns one by one, and the column lookup counts anything left of the
  first one as in it, so a letter's paragraph, drawn from the left margin across the page,
  was wrapped into the narrow column of the amount at the right edge. A group section with
  an object starting in the lead column is now written free-form, where each object keeps
  its own position and width. Measured against Crystal's renders, three letters rise by 47
  points, 18 more reports by 0.5 to 8, and none falls; the corpus goes from 87.56 to 87.67.
- **A group section that holds only a subreport is kept together.** Crystal keeps a section
  on one page where it can: a receipt's duplicate copy, a subreport in the last section of
  the group's footer and longer than what is left of the page under the receipt, starts the
  next page. A group section whose objects fit the table's cells was written as cells, and a
  subreport in a cell is not kept together nor given the room a section's is, so the copy
  began under the receipt and ran on from there. Such a section is now a free-form row, as a
  details section holding a subreport is. Measured against Crystal's renders, three receipts
  rise by 54 to 60 points and three other reports by 4 to 7, and none falls; the corpus goes
  from 87.47 to 87.56 (on an engine with the subreport change above).
- **A subreport with a bottom border ends 2pt below what it prints.** Crystal holds 2pt
  under a subreport object that has a bottom border: once the subreport outgrows its
  section, the section ends that far below it, and Crystal accepts no section shorter than
  the object's bottom and that. A budget list's funding subreport left each project's
  heading 2pt lower than ours for every project above it on the page. The subreport now
  ends with that room, a last empty row of its table's footer. It takes an engine that ends
  a row where the subreport in it ends (Majorsilence.Reporting, not yet released); one that
  does not leaves the page as it was. Measured against Crystal's renders on such an engine,
  which itself lifts 12 reports by 4 to 31 points, 26 more rise by 2 to 47 and one falls by
  4.5; the corpus goes from 87.06 to 87.14 with the engine and to 87.47 with this.
- **A subreport is fed by the fields its links name.** A subreport's links were worked out
  from its parameters' names: "Pm-Table.Column" for a linked column, or a parameter named
  as the parent's. A report's author may link a field to a parameter of any name: an invoice
  links its customer code to a parameter named for the purpose, and a category list its item
  code. Such a parameter was left unfed, the subreport's selection on it let every row
  through, and each invoice printed every customer's rows. The links are now read from the
  file (`SubreportObject.Links`): each names the parameter it feeds and the parent's field
  that feeds it. Of the 2,662 links in the reports measured, 85 feed a parameter whose name
  does not give the field away. Measured against Crystal's renders, a category list rises
  from 17 to 24 and an invoice from 72 to 75, and none falls by more than half a point.
- **A section hidden by a flag the report footer sets prints until then.** A listing hides
  its column headings on the pages that close it: a formula placed in the report footer sets
  a Global Boolean variable, and the heading section, its Suppress box ticked, reads the
  variable in its suppress formula. Until the report footer prints, the variable is False
  and the headings print on every page; the formula was not read, the section was left to
  its box, and the listing printed no headings at all. A Global Boolean that a suppress
  formula reads is now taken as False where nothing sets it, or only formulas placed in the
  report footer do. The pages after the report footer starts are not told apart. Measured
  against Crystal's renders, one listing rises from 13 to 96 and nothing else moves; the
  corpus goes from 87.02 to 87.06.
- **A subreport set to Suppress Blank Subreport prints nothing when it has no records.**
  Given no records, a subreport makes one pass over its group and detail sections; one set
  to Suppress Blank Subreport prints none of it, and the room of the pass stays. A register
  prints each employee's codes in such a subreport: under an employee with none Crystal
  leaves 47pt blank, where ours printed the subreport's column headings and 12pt less. The
  setting is now read (`SubreportObject.SuppressBlank`), and such a subreport's pass is
  written as empty rows of its sections' heights, one a formula suppresses on a field
  included, as the field is null over no record. Measured against Crystal's renders, two
  registers rise from 44 and 46 to 89 and 88, and none falls; the corpus goes from 86.97 to
  87.02. In one report of the corpus Crystal keeps only the subreport's own height instead;
  what tells it apart is not known.
- **An empty page header whose formula never suppresses it keeps its room.** A section's
  suppress formula decides whether it prints, whatever its Suppress box says. A register's
  empty page header has the box ticked and a formula that only sets a shared variable to
  False, so Crystal prints it, 11pt of nothing at the top of the page; it was taken as
  suppressed, and a report with no details table started that much too high. A formula whose
  last statement is False, or assigns False to a variable, now counts as one that never
  suppresses. Measured against Crystal's renders, the one such report rises from 13 to 36
  and nothing else moves; the corpus goes from 86.96 to 86.97.
- **A footer of several sections breaks across pages where Crystal breaks it.** Crystal
  places a footer's sections one by one: an invoice's notes print under its last line, and
  the slip after them starts the next page when there is no room for it. The engine kept a
  footer's rows on a page together, so the notes went to the next page with the slip and
  the first page ended at the last line. Every table now asks the engine not to keep a
  footer's rows together (`KeepFooterRowsTogether`). Needs an engine that knows the option
  (Majorsilence.Reporting); one that does not pages the footer as before. Measured against
  Crystal's renders, 21 reports rise by 1 to 31 points and none falls; the corpus goes from
  86.88 to 86.96.
- **A footer set to Print at Bottom of Page prints there whatever it holds.** The engine
  moves a row to the foot of the page where the row is one Rectangle that asks for it. A
  group footer whose objects fit the table's cells, and a report footer of text alone, were
  written as cells and as one joined text box, with nothing to ask with: a letter's
  signature block and a trial balance's sign-off printed under the last line. Such a footer
  is now written as a free-form row. Measured against Crystal's renders, seven reports rise
  by 4 to 7 points and none falls; the corpus goes from 86.84 to 86.88.
- **A footer set to Print at Bottom of Page prints at the foot of the page.** An invoice's
  totals and remittance slip, in a group footer set to print at the bottom of the page,
  printed straight under the last line of the invoice. The setting is now read, for a
  section and for an area as a whole (`Section.PrintAtBottomOfPage`), and a group or report
  footer that has it asks the engine to print its row at the foot of the page, the rows
  after it following. Needs an engine that knows the option (Majorsilence.Reporting); one
  that does not prints the footer where it did. Measured against Crystal's renders, 53
  reports rise by 1 to 67 points.
- **A grouped report whose details print nothing keeps each group on the page it fits on.**
  Such a report is written as a table of group bands alone, and that table did not ask the
  engine to leave the group footers on their own, as a grouped table with details does: a
  group left a page that had room for it whenever the footers after it did not fit there
  too. A register of four employees to a page printed three.
- **A record of several detail sections breaks across pages where Crystal breaks it.**
  Crystal places a record's detail sections one by one: the first prints at the foot of a
  page that has no room for the second, which starts the next page. The engine moved the
  record to the next page whole, leaving the page a section short. A table whose details
  are more than one section now asks the engine to print each row where it fits
  (`KeepDetailRowsTogether`). Needs an engine that knows the option (Majorsilence.Reporting);
  one that does not ignores it and pages as before.
- **A page footer suppressed by a formula keeps its room at the foot of the page.** Where
  the footer's Suppress box is ticked and it has a suppress formula, Crystal still ends the
  records above the footer's room on every page, the footer suppressed there or not. The
  footer was hidden with its room, or left out when it held nothing, and a record too many
  printed on the page. Its room now stays and the formula hides only what it holds. A
  footer suppressed by the box alone takes no room, as before. Measured against Crystal's
  renders, ten invoices rise by 2 to 19 points.
- **A group's last record stays on its page when the group's footers do not fit under it.**
  Crystal prints a section where it fits and moves the next one to a new page when it does
  not. The engine keeps a group's last row with the footers that follow, so under nested
  groups that close together a record and a page of footers left the page their headers
  were on. A grouped table now asks the engine to leave the row where it fits
  (`KeepGroupFootersWithLastRow`). Needs an engine that knows the option
  (Majorsilence.Reporting); one that does not ignores it and pages as before.
- **A group whose sort direction is a formula sorts as the formula says.** Crystal's "Use a
  Formula as Group Sort Order" overrides the direction the group stores, and the formula was
  not read: a group stored as ascending whose formula is `crOriginalOrder` was sorted, where
  Crystal prints its records in the order they come and starts a group wherever the value
  changes. The formula is read, and where it is one of the constants `crAscendingOrder`,
  `crDescendingOrder` and `crOriginalOrder` the group takes that direction. A formula that
  works the direction out is kept on the group (`GroupDefinition.SortOrderFormula`) and the
  stored direction still applies. Measured against Crystal's renders, 84 reports rise by 1
  to 69 points.
- **A paragraph's indents are read and written**: its left and right indents and its first
  line's, which hangs left of the rest in a bullet. They were not read, so a bullet's wrapped
  lines started under the bullet and a paragraph indented at both sides ran the object's full
  width. Text with an indented paragraph is written as html, each paragraph a division with
  its margins. Needs an engine that sets a division's margins (Majorsilence.Reporting); on
  one that does not, the text prints as it did.
- **A formula named with two spaces in a row prints its value in rich text.** The spaces
  inside its reference were written as html's `&nbsp;`, the formula was not found under that
  name, and the reference printed as written.
- **Text whose font or size changes inside a line prints each run in its own font and
  size**, as Crystal does: a paragraph in Arial that goes on in Calibri, or a larger word
  before smaller ones on the same line, printed whole in one font, and a bullet in Symbol
  printed as a middle dot. Such text is now written as html, each run carrying its family,
  its size and Crystal's line pitch for it, and its lines break in the room of the font of
  most of its letters. Measured against Crystal's renders, 35 reports rise by 1 to 69 points.
- **Text in two sizes whose words change style inside a line prints each size and style as
  Crystal does.** A notice's 12pt underlined heading over 11pt paragraphs with bold words in
  them printed whole in the object's own 10pt, plain and in one alignment: text in more than
  one size was split into a piece per size only where every change of style also started a
  line. It is now split where the size changes, at a line break, and each piece keeps its
  bold, italic and underlined words. Measured against Crystal's renders, 14 notices and
  letters rise by 2 to 43 points.
- **Reset Page Number After on a group footer numbers each group's pages from 1**, its total
  page count too, as Crystal does: five one-group pages that read "Page 1 of 5" to "Page 5
  of 5" each read "Page 1 of 1". The setting was read but not written, so the numbering ran
  on across groups. A suppressed footer, which never prints, resets nothing, as in Crystal.
  Needs an engine that reads RDL 2008's PageBreak on a group (Majorsilence.Reporting #655).
- **Text is set with the font's pair kerning**, as Crystal sets it: "Taxes" and "Total"
  close up by a tenth of an em in Arial, and a space before "A" is shorter. Without it every
  word after such a pair sat a little to the right of Crystal's, the drift growing along the
  line. Every report now asks the engine for kerning, and a line's room to break in is no
  longer widened by half a percent: that allowance stood in for the narrower kerned words.
  Needs the engine's opt-in kerning.
- **Rich text that is justified, holds tabs or may grow prints in its own styles and
  alignments too**, as Crystal prints it: such text stayed plain, so its bold, italic and
  underlined words printed plain and its paragraphs took one alignment. It is now written as
  html like any other rich text: a tab as the engine's `<tab>` at Crystal's quarter-inch
  stops, a justified paragraph spread by the engine, and growing text grown by the lines it
  draws. A field's spaces in a row inside html text are kept, as in plain text, where html
  folded them to one. Its lines break in the style most of its words print in, not the
  object's own: a notice whose object said bold over plain paragraphs broke every line a
  word short. Needs the engine to spread justified html lines, keep the box's tab stops,
  and grow and clip html text as it does plain text.
- **A box that may not grow prints every line Crystal prints in it**, as tall as it is. The
  room left below its lines was worked out at the pitch written, where the engine reads
  the pitch back a little longer: a form's twelfth line of double-spaced 10pt text fell
  0.1pt short of its room and was lost.
- **An empty page header section beside one that holds the page's heading keeps its room**,
  as Crystal prints it at the top of every page. Only the section with something in it went
  into the details table's header, and the empty one was dropped: a certificate's 1.6in
  spacer above its heading went missing, and the whole letter printed that much higher.
- **A section set to Suppress Blank Section whose text fields all print nothing is left out,
  its height with it**, as Crystal leaves it out. It printed blank at its full height: a page
  header of title formulas that came out empty put two budget reports' pages 0.68in below
  Crystal's, and a summary's empty group headers opened a gap above every group. Only a
  section of text fields (string columns, parameters and formulas) is decided this way; one
  holding text, a line, a picture or a number prints as before.
- **Details formatted with multiple columns print side by side, Down then Across, as on a
  sheet of mailing labels.** Record 108 holds the layout (`ReportDefinition.DetailColumns`):
  the detail width and height, the gaps between details and the printing direction. Each
  label printed one to a row down the left edge of the page, the next column's on the pages
  after, and as tall as its section rather than its label. Each now fills a cell of the
  detail height, its address running on to the foot of the cell and cut there, as Crystal
  cuts it. Across then Down is still printed one to a row.
- **A details field set to Suppress If Duplicated prints again on the first record of each
  group**, as Crystal starts the comparison again with every group. It was compared with the
  record before across the group boundary, so a group that opened with the value the last
  one closed on printed it blank. In a group header or footer Crystal prints such a field in
  every instance, as it already printed here.
- **A report parameter prints the value it is given when a stored procedure has a parameter
  of the same name.** A report declaring both `PeriodEnd` and the procedure's `@PeriodEnd`
  gave a value supplied as `PeriodEnd` to the procedure's, which reports list first, and
  left the report's own empty: an income statement's column headings printed "1" for the
  year and its title no period end. The name as written is now matched before the name
  without its `@`.
- **A field that prints more than one line, or that interprets HTML, sits as low in its box as
  Crystal prints it.** Crystal lays such a field out as it does a text object, its first line
  the font's ascent in whole pixels of the device below the top, where a one-line field has
  the ascent in twips: about a point lower in a report set for no printer. Every address block
  built with line breaks, and every HTML field, printed that much high.

**Changed**

- **The libraries, the CLI and the tests target .NET 11 as well as .NET 10.** The .NET 11
  builds compile async methods as runtime async. Round keeps rounding a value such as 1.005
  at the digits as written on .NET 11, whose double-to-decimal conversion is now exact: the
  value is taken to 15 significant digits first, as the conversion did up to .NET 10.
- **The engine is Majorsilence.Reporting 27.0.0-alpha.12**, which sets PDF text with the
  font's pair kerning when a report asks for it. Measured against Crystal's renders with
  kerning on, the reports average 84.6 where they averaged 83.9: 419 rise by more than a
  point and 15 fall, by at most 7, mostly where a line now breaks a word away from Crystal's.
- **The Avalonia viewer builds from the published Majorsilence.Reporting.UI.RdlAvalonia
  package** (27.0.0-alpha.11), where it needed a Reporting checkout beside this one, and
  it and its demo move to Avalonia 12.1.1, which that package needs.
- **The engine is Majorsilence.Reporting 27.0.0-alpha.11.** Html text in a box that may not
  grow shows only the lines that fit, as plain text does, keeping a last line whose letters
  fit. Measured against Crystal's renders it moves no report by more than a point but two
  forms, which rise by 4 to 5.

## v0.4.0

**Added**

- **A group kept together that does not fit in what is left of the page starts on the next
  one**, as Crystal's Keep Group Together moves it, and one longer than a page runs on from
  the top of the next. Each group ran on from wherever the last one ended, so a page held
  the start of a group whose rest was on the page after. Needs Majorsilence.Reporting
  27.0.0-alpha.6, which reads KeepTogether on a TableGroup.
- **A multi-table report renders from one table per Crystal table** (#36). Push each table
  under its name in `RuntimeOverrides.TableData`, and the engine joins them as the report's
  own links say: inner and left-outer joins on equal keys, in the order Crystal applies them.
  A report renders the same from per-table data as from the table a caller joined already,
  and a caller that pushes one pre-joined table through `Data` keeps working unchanged.
- **The report's tables and links are read from the file.** The `QESession` stream, the
  QueryEngine's saved session, is now decrypted and decoded. It gives the parsed report its
  data source, every table with its columns and alias, and its links
  (`ReportDefinition.TableLinks`); `ReportEngine.Analyze` lists them too, in
  `ReportAnalysis.TableLinks`, a new required member (empty for a one-table report). They
  agree with the Crystal runtime's own for every table and link in all three corpora: 79
  links in the public one, 166 in the third-party one and 648 field pairs in the private one.

- **A section's Keep Together and a group's Keep Group Together are read from the file**
  (`Section.KeepTogether`, `GroupDefinition.KeepTogether`), where neither was. They agree
  with the Crystal runtime's for every report in all three corpora: 243 sections that turn
  Keep Together off and 319 groups that keep together. A group kept together now moves
  whole to the next page (above); for a section, a band of fixed height already moves whole
  as Crystal's does, and one that grows needs the engine to measure it first.
- **The report's own record sorts are read** (#31). A converted report now sorts its details as
  the report does, ascending or descending, whatever order the data arrives in. They agree
  with the Crystal runtime's for every report in all three corpora.
- **A subreport with no rows prints its header and footer** (#38), where it printed nothing.
- **A group's top or bottom N prints as Crystal's does**: the Top5USA family keeps only the
  N groups ranked first by the summary, in rank order, while percentages of the grand total
  still count the rest, as Crystal's do. A percentage summary with no format of its own
  prints with two decimals and a percent sign, where it printed a bare number.
- **A formula's result type is read from the file** (#9), so an object showing a numeric
  formula gets the number format the report gives it, where it printed unformatted.
- **More date formats are honoured** (#11): a date showing only two of month, day and year
  with different separators, text before or after the date, and the day of week before or
  after it. Each was checked against what Crystal prints for the same setting.
- **A group footer that lists or totals its group through a variable prints it** (#19).
  Crystal's usual way of doing that takes three formulas: one in the group header resets a
  variable, one in the details adds each record to it, and one in the group footer shows
  it. The footer printed nothing, because an RDL expression has no variables; it is now
  written as the aggregate it amounts to, a joined list or a sum over the group's records.
  Only that exact shape is rewritten; any other use of a variable still prints empty.
- **A formula that builds its value in steps prints it** (#19): an address assembled line by
  line, a value computed through a variable or two, an if that sets a variable. Such a
  formula is reduced to the single expression it computes. One that loops, uses arrays, or
  reads a variable left over from an earlier record still prints empty.
- **The same, for Basic-syntax formulas**, the dialect most production reports use: an
  address built in a Shared variable line by line, a Dim set in an If block, an ElseIf
  chain. Across a corpus of 2,324 production reports, the share of formulas that printed
  nothing fell from 30% to 21%.
- **A box's fill and a line's colour stored with a flag of FF are kept**, where the box drew
  empty and the line black.
- **ReferenceRenderer --synthetic makes up rows for a report that saved none**, renders the
  reference from them and writes them as its data fixture, with the parameter values used.
- **A percentage of a group's total divides by that group's total**, where every percentage
  was a share of the grand total. Needs Majorsilence.Reporting 27.0.0-alpha.5.
- **An empty page header leaves its height below the report header on page 1**, as Crystal
  prints it, where what followed sat that much higher.
- **A tab in a text object is kept**, and goes to the next half-inch stop.
- **A report header holding a field prints in its place**, where with no details table it
  printed below every report header after it.
- **A picture stored first in the file prints**, where it was dropped.
- **An object's Suppress checkbox and suppress formula are honoured**, where every object
  printed. A suppressed object keeps its space, as Crystal's does, rather than closing it up
  and moving what is below it.
- **A group header or footer whose objects stand on several lines prints each in its place**,
  where they were laid out as one row of columns: a group's second and later sections too,
  a band whose one tall object stands beside a column of labels, and a later section
  holding an object wider than its column, such as a paragraph across the page.
- **An object suppressed whatever the data is left out** of the converted report, rather than
  written hidden beside an empty place-holder.
- **A box drawn from one of a group's headers into the next is drawn in both**, as it already
  was across report headers, where it was cut off at the bottom of the first; likewise for a
  group's footers and the page header and footer.
- **A subreport's frame is drawn in its own colour**, where every one was black.
- **Report Title prints nothing for a report with no title**, as Crystal does, where it
  printed the converted report's internal name.
- **A date column with no time of day prints only the date**, the machine's short date, where
  on the machine's formats it printed a midnight after it too. **A date and time prints both**,
  in its own time format, order and separator ("31/01/2024  04:00PM"), where it printed the
  date alone; a time of day prints its time.
- **A page header section that is only a band of colour is drawn**, where it was dropped and
  the table below it sat that much higher.
- **New Page After on a group header that prints nothing starts a page for each group**, as
  Crystal does, where the groups ran on together.
- **New Page After N Visible Records on the Details area starts a new page after every Nth
  record**, as Crystal does, where the records ran on. N is the area's count or its formula,
  a parameter on a half-page receipt, and 0 is no break; the footers that close the Nth
  record's groups stay on its page. It is read as `Section.NewPageAfterRecords` and
  `NewPageAfterRecordsFormula`, and agrees with the Crystal runtime's for 422 reports, every
  one that sets it among them. A report whose details have a suppress formula, or whose group headers print, is
  left without the break for now.
- **A New Page After formula on the Details area starts a new page after the records it
  holds for**, as Crystal does, where the details ran on. One that reads only a parameter
  breaks after every record or none, "RecordNumber = 18" after the 18th, and the footers of
  the groups a record closes go to the new page with what follows, as Crystal's do. It needs
  an engine that tests PageBreakCondition at the end of a group, as Majorsilence Reporting
  27.0.0-alpha.8 does, which this release moves to; an earlier one breaks after every record.
- **A parameter passed through Trim (and the other string-only functions) stays a string**
  when the result is joined with "+", where it was taken for a number and a blank one
  printed "0".
- **An empty text object prints nothing and still draws its border**, where it printed its
  own name.
- **Lines of text are set at Crystal's pitch**, a whole number of screen pixels for each font
  and size, and at the paragraph's line spacing (one and a half, double), where they were set
  at the font size. A growing field drawn shorter than one line at that pitch keeps the
  engine's own line height, so that its one line does not grow every row of a table.
- **A date prints in the format its object gives it** when it is embedded in a text object,
  a date formula, a date parameter or Print Date and Data Date, where it printed the machine's
  short date.
- **A growing field moves nothing else in its section**, as in Crystal, where a growing field
  prints over what is below it and only the section grows to hold it. Everything below it
  moved down by all of its growth, in every column: a name and address over several lines
  pushed the rest of a letter, and the fields beside it, down the page.
- **A report with no page setup prints on the paper and the way round its printer settings
  name**, where a landscape report printed portrait. One with no printer settings that
  follows its printer's paper takes a portrait printer's quarter-inch default margins, where
  it took a sixth of an inch and its text wrapped wider than Crystal's.
- **A summary of a formula prints its total** ("Sum of @Amount"), where it printed its name,
  and so does a summary embedded in a text object ("totally {Sum of @Amount}").
- **A formula that builds a value line by line under many conditions prints it**: each "if"
  that only adds a line now adds it once, where the whole value was written out on both
  paths and doubled with every "if", so that an address of seven optional lines passed the
  length allowed and printed nothing.
- **A label a formula chooses by parameter prints**, when another formula writes the same
  Shared variable too: the choices it makes print, and only the case it does not cover
  prints empty, where every case did.
- **Strings compare as Crystal compares them, ignoring trailing spaces**: "" = " " and
  "ab" = "ab   " are true, and "a" < "a " is not. A section shown when
  `Mid({?Code}, 1, 1) <> " "` is false was hidden for a blank parameter, and a padded
  code from a fixed-width column did not match its value.
- **A parameter has the type its report declares**: Number, Currency, Boolean, Date, Time,
  DateTime or String, where a Number, a Boolean and a DateTime were read as strings and then
  typed by how a formula used them. A string compared with "" was taken for a number, and a
  column it hides was hidden. A pick list is kept for a string parameter only, since for a
  number it is read as the descriptions alone.
- **A subreport's parameter takes the main report's parameter of its name**, or the one a
  `Pm-?` link names, before a column or a formula that shares the name; and one matched by
  name alone is fed a column only of its own kind. A date parameter was given a formula's
  sentence, and a Boolean stored-procedure parameter a column of numbers, and the render
  failed once parameters had their declared types.
- **A blank string parameter is empty**, as Crystal has it, where the engine wrapper gave it
  a single space that the engine once needed: its length was 1, and an address built from
  the parameters that are set printed blank lines and grew its band by them.
- **A section in a suppressed or hidden area stays out whatever its suppress formula says**,
  as in Crystal. A formula that came out false printed the section anyway, and a statement's
  hidden header strip printed above every statement, pushing each on to a page of its own.
- **A group header or footer set to underlay the sections after it prints under them**, as
  Crystal prints it, where it took a row of its own: a statement's crests filled a page and
  pushed the statement on to the next.
- **A printed group band left of the first detail column keeps its place.** A statement
  printed from group footers across the page, its details suppressed, was re-based on the
  hidden detail column three inches in, and its left half drew over its right.
- **A text object's runs are read with their fonts** (`TextObject.Runs`): a bold label and the
  plain value after it, an italic word in a sentence.
- **ReferenceRenderer --synthetic** keeps a report's Command parameters, gives its parameters
  values its record selection keeps rows for, and skips a column a table lists twice.
- **A cross-tab on a formula prints**, its rows or columns and its summaries, where they were
  dropped and the grid with them; several summaries in a cell stack one above the next, as
  Crystal sets them, and a cross-tab with no row groups prints.
- **Two cross-tabs grouped on the same field render**, where the duplicate grouping name
  failed the whole report.
- **ReferenceRenderer --rows writes a data fixture for reports whose saved rows the runtime's
  rowset will not give**, from the runtime's own CSV export of them; `--rows-export` uses that
  route directly.
- **A column named only in the record selection takes its table from there**, where with two
  tables sharing the column it could read the wrong one and the selection keep no record.
- **ToText of a number column prints two decimals and grouped thousands**, as Crystal's does,
  where it printed "50" for "50.00".
- **A formula that shares its name with a database column prints the formula**, where every
  placed one printed the bare column.
- **A page footer showing a formula that reads no data stays at the foot of the page**, and a
  page header or footer made of several sections prints all of them, where only the first
  printed.
- **Short formula and parameter references ("@Qty") are read**, where the object printed its
  own name.
- **A formula that numbers the records as they print** ("n := n + 1") prints 1, 2, 3, where
  it printed nothing, and a row colour formula reading it alternates as Crystal's does.
- **A number or date set Left prints on the left**: Crystal's Default alignment and Left were
  both read as Left, and a number set Left printed on the right.
- **A box drawn from one report header into a later one is drawn where Crystal draws it**,
  where it was drawn at its record's height in the first header and pushed everything below
  it down. Where a line or box ends is read from the file (`ShapeObject.EndSection`,
  `EndBottomTwips`).
- **A chart or cross-tab in a later report header prints below the headers above it**, where
  it printed at the top of the page over them.
- **A text object's paragraphs start new lines**: a heading over two lines, or a name over a
  title, printed as one line run together.
- **A report header set to underlay the sections after it** lets them print beside or over
  it, where they printed below it.
- **A group header summary drawn away from its column prints where Crystal draws it.**
- **A section's colour formula colours its rows** (alternating row colours, colour by value),
  where every row took the section's fixed colour.
- **Data Date and Data Time print their values**, where they printed "[Data Date]".
- **A null field compared with '' counts as empty**, as in Crystal: a band suppressed when a
  field is '' is hidden where the field is null.
- **SQL Expression fields print their values**, where they printed "[%Name]".
- **New Page Before on a group starts a page between groups**, not before the first one,
  which left page 1 holding only the report's headers.
- **A group footer prints only what it holds**: no total in a column it leaves empty, and its
  objects where Crystal places them.
- **Lines and boxes are drawn as Crystal draws them**: a box's fill, line colour, width and
  style, a line's style, colour and width, and lines straight across or down the page.
- **A single Details section of labels, boxes or stacked fields prints as laid out**, where
  only its fields printed, one per column.
- **A running total prints in its number format** ($12,424.80, not 12424.800000000001).
- **A chart grouped "for each week" (or month, ...) by its own on-change-of** charts those
  intervals, where it charted every record.
- **A report prints within its own page margins**, read from the file, where every report
  used a sixth of an inch: a report set to half-inch margins, or to Crystal's default
  quarter inch under a portrait printer, no longer prints up and to the left of where
  Crystal puts it.
- **A grouped report with nothing in Details prints every group**, where it printed the first
  group's header and footer once: each group's sections print once per group, and the empty
  Details still take their space for every record, as in Crystal.
- **A group on a date breaks on its interval** ("for each month", week, quarter, year, hour
  and the rest): one group per interval, sorted in time, named as Crystal names it ("2024-01",
  a week by its Sunday), and a chart over the group charts the same intervals. A descending
  group sorts descending, where it printed ascending and repeated its header on every page,
  and "repeat group header" is read from where the file keeps it.
- **Charts print as Crystal draws them** (#16): the right chart type (fourteen group charts
  read as pies are stacked bars), title, axes with axis titles and labels at Crystal's sizes
  and weights, gridlines and legend. A pie draws as one pie of the groups, one-series bar
  charts give each bar its own colour, and a chart over a top-N group shows only those groups
  in rank order. Report-footer charts in tabular reports are no longer dropped, and every
  chart names its dataset, so a chart in a subreport no longer stops the report rendering.
- **Cross-tabs print in the file's own layout**: cell and header sizes, cell margins, grid
  lines, the Total row and column (honouring both suppressions, first or last as the file
  places them, in the grand-total colour), and each value in its own font and number
  format, with 0 for an empty intersection.
- **A report with several Details sections prints one line per band under each record**
  (#7), each object where its band draws it, where they were flattened into one line. Each
  band's own suppress formula applies: section formulas sharing a name (every section's
  visibility formula is called Section_Visibility) are told apart by the position the file
  records for each, where every section used to get the last one read.
- **A formula that sets a Shared or Global variable only under conditions prints**, when
  no other formula writes that variable: a label chosen by a parameter, an address whose
  first line is optional.

**Changed**

- **The engine is Majorsilence.Reporting 27.0.0-alpha.10.** A record selection on a
  parameter is applied with the parameter's value, where data given to the engine was
  filtered before any parameter had one; a pie of one slice is drawn whole, and each pie is
  centred in its share of the chart; a table row too tall for what is left under its
  repeated header prints once below it, without the header twice; rich text sits inside
  its box's padding once, and each of its paragraphs keeps its own alignment. A required
  parameter that was not supplied now goes to the engine with no value rather than its
  type's stand-in (today, for a date), so a record selection reading it lets every record
  through, as it is written to, and the parameter prints empty.

**Fixed**

- **Each paragraph of a text object prints in its own alignment**, as Crystal aligns it: a
  form's centred heading over lines at the left printed with every line centred, as a
  textbox has one alignment. A text that may not grow, without tabs, whose printing
  paragraphs are aligned apart is now written as html, each paragraph in a `<div>` of its
  own alignment, breaking its lines short through `<Custom><WrapInset>` so each is aligned
  against the object's own edges; a text split into one textbox per font gives each piece
  its paragraphs' alignment. Justified paragraphs print at the left in html, so text only
  justified or at the left stays plain. Needs the engine to align html lines by paragraph.
- **Words in bold, italic or underline inside a text object print in their own style**, as
  Crystal prints them: a notice's service and contact, in bold inside a plain paragraph,
  printed plain, since a textbox has one font. A text that may not grow, in one font and
  size, whose runs differ only in style is now written as html, each run in its own tags.
  Needs the engine to draw html text inside the box's padding once, not twice.
- **A field set to interpret its text as HTML prints its tags as styles**, as Crystal draws
  them: a pay listing's "<b>Pay Period:</b>" printed with its tags, where Crystal prints
  "Pay Period:" in bold. The option is read from the field's string format record, and such
  a field is written with Format html, which the engine draws as rich text.
- **A justified paragraph's lines reach the object's right edge**, as Crystal spreads them,
  while still breaking where Crystal breaks them. The room Crystal's lines break short by
  was padding on the right, which the engine also spread the justified lines to, so a
  letter's paragraphs stopped about 31pt short of their edge. A justified object now asks
  for it as `<Custom><WrapInset>`, which needs Majorsilence.Reporting 27.0.0-alpha.10.
- **A tab prints at Crystal's tab stops, a quarter inch apart**, from the object's left edge
  whatever its font. The engine's stops are half an inch apart, so a signature set in by
  fourteen tabs, 3.5 inches in Crystal, ran past the width of its box, wrapped, and
  printed at the margin. A text object, or a field whose formula writes a tab, now asks for
  18pt stops (`<Custom><TabStopInterval>`), which needs Majorsilence.Reporting
  27.0.0-alpha.10; that release also keeps a run of tabs at the start of a line at its
  stops and keeps a paragraph's indent when it wraps.
- **Text after an empty first paragraph prints in the alignment of its own paragraphs**, as
  Crystal sets it: an invoice's closing message, centred, typed after an empty paragraph set
  at the left, printed at the left. A text object took its first paragraph's alignment,
  whether that paragraph printed anything or not; it now takes that of the first one that
  does.
- **A details field set to Suppress If Duplicated prints only where its value changes**, as
  Crystal prints it: a column repeating one customer or code prints it on the first record
  of each run and leaves the records after it blank. The flag was not read, and the value
  printed on every record. Fields in group and page sections still print every time.
- **A group in original order on a formula prints its records in the order they come**, as
  Crystal prints it, an instance starting wherever the formula's value changes from one
  record to the next. Such a group sorted on its value and gathered every record with that
  value into one instance, and the groups in original order inside it then sorted too:
  only a group on a database column was numbered in runs. The renderer now evaluates the
  group's formula on each record, through the record selection probe it already runs, and
  numbers the runs on those values.
- **Text in one font and size with some words in bold or underlined prints in that size**,
  as Crystal prints it, where it ended in an empty paragraph in another size: a notice's
  14pt paragraph, with its service and contact in bold, printed in the 10pt of the empty
  line after it. The text's own size was taken only when its runs matched in every way,
  bold and underline included; now the family and size are enough, and the object keeps
  its own bold, italic and underline.
- **A Print Date or Data Date in a text object prints in its own date format**, as a placed
  one does: a letter's "{Print Date}" set to "October 23, 2026" printed the machine's short
  date. The format of a field embedded in a text was applied only to date columns,
  parameters and formulas; the special dates always took the machine's short date, which
  stays theirs when the field is on the machine's formats.
- **A section that grows and does not fit in what is left of the page prints whole on the
  next one**, as Crystal's Keep Together moves it, and one longer than a page runs on from
  the top of the next. A report footer holding a subreport started at the foot of the page
  and broke across it. A band of fixed height already moved whole; one that grows, through
  a subreport or an object that may grow, is now marked `KeepTogether` for the engine, which
  moves it once it has run (Majorsilence.Reporting 27.0.0-alpha.6 and later). Page headers
  and footers, and sections that turn Keep Together off, are left as they were.
- **A report header that needs a data scope is followed from where it ends**, as Crystal
  prints report headers one after another: the next band starts right below it, and moves
  down when a field in it grows. Its table was 1pt taller than the band, for a placeholder
  row that never prints, so the band below overlapped it: a header that grew printed over
  the one after it, a subreport's rows started some 85pt below its column headings, and on
  the engine after 27.0.0-alpha.8 everything below the first report header printed 1pt high,
  charts and all.
- **A field that may not grow prints on one line, cut off at its box's right edge**, as
  Crystal prints it, and so do a number or a date that may grow and a text that may not grow
  in a box one line tall. The engine broke such a value onto a second line wherever its box
  had room for one, so a ledger's names in boxes with room for two lines printed their last
  word under the rest; a value's own line breaks still start new lines, as many as its box
  holds. Uses the engine's NoWrap, in Majorsilence.Reporting 27.0.0-alpha.8. A detail field
  in a column narrower than itself is cut at its own edge too, not the column's: a label's
  address, in a column as wide as the gap to the name above it, printed as a dot.
- **A section set to underlay the sections after it takes no room, and they print over it,
  as Crystal prints them.** A group header's later sections, its inner groups and details
  print from its top, a footer's later sections from its top, and a Details section's later
  sections in the same record; the group's own footer, the next record and the next group
  print below it. A page header's whole page prints over it. A receipt's header, drawn under
  its lines, took a row as tall as the receipt and pushed the lines below it; a bill drawn
  over its watermark printed below it, most of it on the next page; and a page header's
  picture down the side of the page filled the page. One that nothing prints over is an
  ordinary section, as Crystal has it. Each such section is a row of no height whose
  Rectangle is marked `<Custom><DrawBeneath>true</DrawBeneath></Custom>`, which needs
  Majorsilence.Reporting 27.0.0-alpha.9, the release that reads that marker.
- **A group's name referred to as "Group #1" alone prints the group's name**, as Crystal
  prints it. Older reports name the field that way, placed on its own or embedded in a text
  as "{Group #1} - {Orders.Customer}", and it printed as "[Group #1]" or the braces themselves.
- **A group footer of no height with nothing in it takes no room**, as Crystal closes it
  up. It was given a line of its own, which doubled the pitch of a group that changes on
  every record and pushed a summary page's boxes down.
- **A group footer's total placed clear of the column it totals prints where it is
  placed.** It went into that column's cell, a column's width to the right of where Crystal
  prints it, and its label beside it; the footer is now laid out free-form, as one whose
  extra objects stand out of place already is.
- **A group in original order prints its records as they come when the report lists a
  table it never reads**, as Crystal leaves such a table out of the query. Any second table
  kept the groups sorting on their values, so a report naming its procedure twice gathered
  each category into one sorted instance.
- **A paragraph embedded as a document prints across the whole of its object, as Crystal
  prints it.** Its picture, a metafile far wider than it is tall, was cut to the raster's
  width alone and kept its height, so each line was squeezed to a quarter of its width; and
  every embedded picture was fitted inside its object keeping its shape, where Crystal
  stretches a picture to its object across and down. A notice's paragraphs printed in a
  narrow column at the left, and a logo drawn wider than its picture printed narrower.
- **A metafile picture prints in Crystal's colours and an embedded object's outlines at
  Crystal's weight.** A WMF can carry an enhanced-metafile copy of itself in its comments,
  and GDI+ drew that copy in place of the records, leaving out the raster operations a logo
  masks its bitmap with: a faded watermark and a coloured logo printed solid black. A
  picture's copy is now played with GDI, as Crystal plays it. An embedded object's cached
  presentation prints from its own records, mapped across its window, so a watermark drawn
  with one-point outlines keeps them, where the copy drew hairlines.
- **A report header taller than what is left of the page moves on alone**, as Crystal moves
  it. Report headers that need a data scope were written as rows of one table, kept together,
  so a letter whose first page held a long paragraph and the next page the rest went to the
  second page whole and left the first blank under its title. Each is now a table of its own.
- **A template that stores no page, or whose page follows a printer, takes the paper as
  Crystal does.** One with no page setup and no printer settings prints on its printer's
  paper and is now marked so (`PageLayout.PaperFromPrinter`), where it kept Letter whatever
  the printer held; one set for No Printer is formatted for the screen and keeps the page it
  stores, where an A4 printer's paper replaced it.
- **A group in original order prints its records as they come, as Crystal prints it**: a new
  instance starts wherever its value or a group's above it changes, so one value can head
  several instances, and the groups inside it and the record sort fields sort nothing, since
  they come after it in Crystal's list of sort keys. The engine sorts the rows by every
  group's value, so each value was gathered into one instance and the groups printed in
  alphabetical order: a statement listed in posting order printed its departments sorted
  with every department's records together, on fewer pages than Crystal's. The renderer now
  numbers each group's runs in Crystal's order (`TableJoiner.AddGroupRuns`) and the group
  breaks and sorts on the number first; data without the column groups on the value as
  before.
- **A report on Ledger paper in portrait prints on a page 17 inches wide and 11 tall, as
  Crystal prints it.** Ledger is Tabloid's sheet the other way round: 17 by 11 in portrait.
  The paper's orientation was applied by putting the shorter side across for portrait, so a
  portrait Ledger report printed on an 11 by 17 inch page, its columns past the right edge
  and half the page empty below them. Printer settings that give a paper and an orientation
  now print the paper as it is stored for portrait and turned for landscape.
- **A growing field whose line is a whole number of pixels grows to that line, as Crystal's
  does**, and a string ending in a carriage return prints no line after it. The engine reads
  an 11.25pt line, exactly 15 pixels, a little over and measures it 16, so every row of a
  listing in Arial 9 was 12pt where Crystal's is 11.25pt, and the rows drifted down the
  page. A formula's last Chr(13), alone or before a Chr(10), is a line break to the engine
  too, and an address ending in one printed a line taller than Crystal's.
- **A subreport moves nothing else in its section when it grows**, as Crystal prints it: a
  bill's usage graph, run as a subreport, prints beside the charges listed below its top. The
  engine moved everything below the subreport in its band down by all of its growth, so the
  charges printed below the graph and the rest of the bill a third of a page lower. Its frame
  is now held in a frameless Rectangle down to the band's bottom, as a framed growing field's
  is. A second subreport placed under a first keeps its place as well: the Crystal runtime
  prints it over the first's rows once they reach it.
- **A picture in a section set to underlay the sections after it prints behind them, however
  many it runs down past**, as a bill's watermark does. One running past the first section
  over it was left in a row of its own, which filled most of the page and pushed the bill
  down; it now goes into the row of the section it ends in, from above that row's top, and
  is drawn beneath everything else on the page. A grouped report with no detail columns now
  takes its underlays too, where every underlaid section printed as a row of its own.
- **A chart's second group-by draws a bar for each of its values**, as Crystal's "subdivided
  by" does, listed in the legend: a usage graph on change of month, subdivided by year. It
  was written as a second level of categories, and the engine drew no bars at all.
- **ToText of DateValue, CDate or Date prints the date alone**, the machine's short date, as
  each gives a Date, where of a date and time it printed a midnight after the date.
- **A letterhead whose name and address are in different sizes prints each line in its own
  size, as Crystal does.** A text object that may not grow, whose lines are each in one
  font and short enough not to wrap, is written as one textbox for each run of lines in the
  same font, stacked at each font's line pitch. A textbox has one font, and the whole
  letterhead printed in the address's 10pt under an 18pt name. A label typed with a final
  Enter, or ending in a line of tabs, in another font prints in its text's font: a column
  heading in 12pt with an empty 8pt line after it printed in 8pt.
- **A letterhead line that fits its box prints in its own size, and so does a letter whose
  last paragraph wraps, as Crystal prints them.** Whether a line fits is now measured in its
  font's own character widths, as the engine sets it, against the room the engine breaks
  lines in; a generous estimate kept a cheque's 11pt bold name, which fits, in one textbox
  with its 10pt address. The widths of seven common families are part of the converter, so
  a report converts the same whatever fonts the machine has. The last run of lines keeps the rest of the box, so its paragraphs may wrap, where
  a letter's 12pt heading printed in its body's 10pt. A final run of tabs in another size no
  longer keeps a certificate's text in one textbox not broken where Crystal breaks its lines.
- **A formula reads the column of the table it names where another table has a column of
  the same name**, as a group already did. A certificate's owner address, a formula of the
  customer table's Address1 beside a property table's ADDRESS1, printed the property's
  address in its place.
- **A number embedded in a text object prints in its own number format**: "owing
  ${@Total}" prints "$5,096.00", where it printed "$5096". The embedded field's number
  records are read as a placed field's are.
- **A report header suppressed outright takes no room, and a report that reads no table
  prints its report footer below its Details.** A suppressed header that needed a data
  scope was written as a hidden table, whose height the engine closed up, and a loan list's
  rows rose into the blank page header above them. A letter's report footer was set under
  its report header, so its signature printed across the first lines of the letter.
- **A subreport prints nothing past the right edge of the object it is placed in**, as
  Crystal cuts it there: a receipt laid out across the page, placed in a subreport 2.6in
  wide, prints its first column and the start of its second. Every column printed across the
  page beside it. An object that starts past the edge is left out and a line or box that runs
  past it ends there; text that runs past it still prints whole.
- **A subreport in one of a group band's cells prints where Crystal places it**, at its own
  depth in the band and as wide as its object. Written straight in the cell, the engine
  counted the page's left margin twice, and the subreport printed a margin's width to the
  right, as wide as its column; it is now written in a frame, as a free-form band's is.
- **A group's caption drawn at the band's left keeps its place over a field suppressed under
  the first column**, as the suppressed field prints nothing there. The caption gave up the
  lead column to it, so a customer's name, with the customer's address fields hidden beneath,
  printed one column to the right of where Crystal prints it.
- **A text field at Crystal's default alignment prints at the left of its object, whatever its
  values hold**, as Crystal goes by the field's type. RDL's General goes by the value the
  engine is handed, so a text column whose values were all digits, item codes or account
  numbers, printed at the right with the numbers, away from its heading. Such an object is
  now written Left, as a date at the default already is, and so is an on-demand subreport's
  caption, an account number in a trial balance's first column, say.
- **An address built line by line in a Shared variable prints, starting from what its reset
  formula left.** A Basic-syntax formula that adds each line that is not blank to a Shared
  variable reads the variable before writing it; another formula empties it, often in a
  suppressed page header, whose formulas Crystal still evaluates. Read as an earlier
  evaluation's leftover, the address printed nothing, and a section suppressed when it is
  empty never printed. A group footer's list kept in a variable printed nothing too when its
  formulas named each other in a comment ("//{@reset} goes in the group header"), which was
  taken for a use elsewhere.
- **A string's last line break prints no line**, as Crystal prints it: the Crystal runtime
  exports "a" + chr(10) as one line and "a" + chr(10) + chr(10) as two. The engine starts a
  line after every line break, so an address ending in line breaks, or a footer's list of a
  line per record, grew a line taller than Crystal's and pushed everything after it down.
  A string formula that writes a line break now prints without its last one.
- **A field whose text is empty draws no border**, as the Crystal runtime draws none for "",
  where it does for " ". A bill's comment line, ruled above for when there is a comment,
  drew its rule across every bill without one.
- **A group header's column labels print over their own columns, and a header holding only
  objects suppressed whatever the data prints no group name.** A further header at a group
  level wrote its labels into the table's cells in the order the file lists them, so a
  heading listed out of turn printed in another column ("Amount" beside "Issued", with the
  amounts at the right), and its rule was dropped; such a header is now laid out as Crystal
  places it. A header whose only field is suppressed printed the group's value in bold and
  the suppressed field beside it.
- **A growing field drawn shorter than its line takes the line, as Crystal's does.** Crystal
  makes a growing field or text object that holds any text at least one line at its pitch
  tall: through the runtime, a field of Arial 8 drawn 180 twips tall makes its section 210
  twips in a report set for no printer, and 185 in one set for a printer. Such a box was
  measured at the engine's own line with the room below it in its section added, so every row
  of a listing grew a little and the rows drifted down the page, while a group header that
  grows in Crystal did not grow. It is now set at Crystal's pitch, and a row grows to the line
  only where the line reaches past it.
- **A number whose Currency Symbol is a formula prints the symbol the formula gives**, a
  parameter's text, say, or none where it is empty; it printed the "$" its format holds. A
  Currency Symbol Type formula picks the format with a symbol, without one or floating, where
  it reads no Next or Previous (the engine reads every earlier row for each).
- **A group header's field that is no detail column prints where it was drawn.** It filled the
  first empty cell after the group's name, so a ledger's opening balances, drawn under its
  amount columns, printed under the first columns after the name; such a header is now
  written with every object in its own place, as a group footer already was.
- **A group on one table's column prints one group for each of that column's values, where
  another table has a column of the same name**, as Crystal groups on the table the group
  names. The DataSet held one field for the name, the first table's, so an invoice grouped
  on its invoice table's customer code and printing its customer table's was split into one
  invoice per customer row wherever the two tables were not linked, its totals each a part
  of the whole. The column is found where the file names it by column alone, and where it
  lists the name for the other table only. A report header whose every object is suppressed
  and that is set to Suppress Blank Section takes no room, where it took its height above the
  page header, and a group header whose objects all sit across from its first column prints
  no group name of its own, where it printed the group's value over the first label. A
  Details field printed under another and reaching across it, an invoice line's remarks
  under its number, keeps its own width, where it was held to the few twips between the two
  fields' left edges and broke after every word.
- **A date, time or date and time at Crystal's default alignment prints at the left of its
  object**, as Crystal prints it. The converter left its alignment unset, which the engine
  reads as RDL's General, and the engine after 27.0.0-alpha.6 resolves General as the RDL
  specification does, putting a date at the right with the numbers: a list's dates printed
  against the right edge of their boxes, away from their headings. Such an object is now
  written Left. A number at the default is still written General, which puts it at the right
  as Crystal does.
- **A running total counts, averages or takes the largest value as Crystal's does, and adds
  only the records its formula picks whatever it does.** Its operation was read from the wrong
  place in the file, so every running total was a sum: a count of a text column printed blank,
  and an average printed a sum. It is now read where the file records it, and agrees with the
  Crystal runtime's for every running total in all three corpora. A count with an evaluate
  formula gave the records the formula leaves out as Nothing in the second branch of an IIf,
  which the engine converts to the first branch's type, so a count of a number printed blank;
  Nothing now comes first. A distinct count counts each value once, and a maximum, minimum or
  average with an evaluate formula takes only the records it picks, an average as their sum
  over their count; all three took every record.
- **A formula's If with no Else gives a number field's 0 where its test fails**, as Crystal's
  does. It gave Nothing, which the engine failed to convert to the field's type, so the
  formula printed blank and a total of it failed.
- **A balance-forward statement prints its opening balance and its running balance as
  Crystal does.** NthLargest(1, x, {group}) is the largest in the record's instance of that
  group, as a summary over a group is, where it was the largest in the whole report: every
  account's statement opened at the largest balance forward of all of them. A running balance
  kept in a variable, set to the opening figure in the account's group header and added to in
  the details or in an inner group's footer, now prints the opening figure plus the amounts so
  far; the variable made it print nothing. A group header whose first object is a formula
  prints the formula, where its cell printed the group's own field. A section suppressed by its
  own checkbox stays suppressed under its area's suppress formula, as the Crystal runtime lists
  that formula on the area and none on the section; read as the section's own, superseding the
  checkbox, two empty spacers printed and pushed the statement down half an inch. An empty
  page header under a suppressed one is the gap above the details, as a lone one was, and one
  suppressed by a formula is a row hidden where the formula is true; without them a statement
  printed 0.95in above Crystal's.
- **Next and Previous in a suppress or new-page formula are the records Crystal prints after
  and before the current one**, across groups, and a condition that reads one past the last
  record or before the first is false. Both walked the rows in the order they were read, or
  stopped at the end of the group, so a section suppressed until the last line of a source
  printed under every line once the rows were not already in order. A group's New Page Before
  or After formula reading Next, Previous, OnFirstRecord or OnLastRecord was dropped for a
  break after every group, the last one too, which put the report footer on a page of its own:
  the condition is now kept, read on the group's first or last record as Crystal reads it, and
  "Not OnLastRecord" on a header that prints nothing starts no page after the last group.
- **A row that grows ends where its tallest object does**, as Crystal grows a section to the
  bottom of the object that grew rather than by what it grew. The room a table cell had below
  a growing field was added to it: a list's three-line addresses, in 9.25pt boxes on 11.05pt
  rows, made rows 29.05pt tall where Crystal's are 27.75pt, and the list drifted a third of an
  inch by the bottom of the page.
- **A group section with nothing in it takes its height, and a line or box in a group header or
  footer is drawn**, as in Crystal. A second section at a group's level with nothing to put in
  a table cell wrote no row at all, so a listing's blank spacer under each account's address
  was gone, and a rule under each group, with nothing but the rule in its section, was
  dropped. A section set to Suppress Blank Section, now read from the file
  (`Section.SuppressBlank`, which agrees with the Crystal runtime's for every section it lists
  in all three corpora), still takes nothing when it is empty.
- **A label that may not grow, in a box one line tall, prints on its one line**, as Crystal
  sets it there and cuts it off at the box's edge rather than breaking it into lines. It was
  broken where a taller box breaks, and the one line kept only its first words: "Last Three"
  of a three-word label Crystal prints all but the colon of.
- **A running total evaluated on a change of group adds the first record of each instance of
  the group**, as in Crystal, where it added every record: a vendor's open balance, repeated
  on each line of an invoice and totalled once per invoice, came to the sum of every line's.
  An instance starts where the group's value or an outer group's changes, a date group's with
  each of its intervals, so an invoice in a new month counts again, and a detail line already
  shows its instance's first record. This holds for a sum, count or average that starts again
  with a group. One that runs over the whole report still adds every record: telling each
  record from the one before it across the whole report costs the engine a read of every
  record before it, each time a group footer reads the total. So does a maximum or minimum,
  a total that starts again inside the group it is evaluated on, and one on a group in a
  specified order.
- **A number or a date a formula turns into text prints as Crystal's ToText prints it.**
  Given the decimals, ToText(x, 2) still groups the thousands, "1,045.00 * 1,147.00",
  where it printed "1045.00 * 1147.00". ToText of a number formula or parameter prints two
  decimals, as of a number column, and so does ToText of a number column gathered into a
  print-time variable, which printed "586" for "586.00". ToText of a Date - a column,
  parameter or formula with no time of day - prints the machine's short date and nothing
  else, where it printed a midnight after it.
- **A Date parameter or formula prints its date and no time**, placed on the page or set in
  a text object, as a Date column does: an invoice date printed "2024-01-01 12:00:00"
  where Crystal prints "2024-01-01".
- **Print Time, Data Time and Modification Time print in their object's time record**, as
  in Crystal, which uses it on the machine's formats too: a listing's "Printed: 3:05:07PM"
  printed the machine's long time, "3:05:07 PM".
- **IsNull of a picture field is still True where the report converts database nulls**, as
  in Crystal, which has no default for a picture. Since nulls read as defaults, IsNull of
  every database field was False, so a section or image hidden where a record holds no
  picture printed anyway, as an empty band that could push the page onto a second one. A
  column a database image shows keeps the null test.
- **A formula's summary over a group, Sum({T.Amount}, {T.Account}), is that group's total**,
  as Crystal gives it for the record the formula is evaluated on: the account's total on
  each of its lines and in its footer, and the last account's in a footer of the group
  around it. The group argument was dropped, so a formula, which becomes a calculated field,
  summed every record in the report: a bill's current charge and amount due came to the
  whole run's. Count, Average, Maximum, Minimum and DistinctCount over a group do the same.
  A group on a date's interval, Sum({T.Amount}, {T.Posted}, "monthly"), still sums the
  whole report.
- **A line of text breaks where Crystal breaks it.** Crystal measures a line, to decide
  where it breaks, in a font whose em is the object's point size, though it draws the
  smaller em GDI gives that size; so its lines stop about a tenth short of the right edge.
  The engine measured the font it draws against the whole box, and kept on one line what
  Crystal breaks: 8pt bold column headings 58.5pt wide printed on one line where Crystal
  prints two, and a list's growing name column set "Lee Ann Smith Jones" on one line where
  Crystal ends the line before "Jones". A text object and a text field that can grow are
  now given the room Crystal measures against, whether placed on their own or in a table's
  cells, taken off the side away from their alignment: from the font's hinted 96-dpi widths
  for a report set for no printer, and its 600-dpi ones for a report set for a printer. A
  table cell keeps the padding that holds its text inside its field, and is narrowed only
  by what its column leaves beyond Crystal's room. Against the Crystal runtime's breaks in
  random text of five families from 7 to 14pt, 4% of the engine's break decisions now
  differ from Crystal's for a report set for no printer and 1% for one set for a printer,
  where 27% did.
- **A number prints with the currency symbol, negative format and zero text its object
  sets**, as in Crystal. The numeric format record was misread: what was taken for "show
  the symbol" is the negative format, and what was taken for "apply the symbol and grouping"
  is the thousands separator alone. So every column that stores a "$" and does not show one
  printed it - an invoice list's balances, a budget's amounts - and every amount with a
  symbol ended in a space where Crystal leaves one only for the ")" or "-" of a bracketed
  or trailing-minus negative: a receipt's tendered amount stood a space short of Crystal's.
  Negatives now print bracketed or with a trailing minus, a symbol goes before or after the
  number and inside or outside the sign, zero prints as the report's text for it ("-",
  "NIL") or not at all, and a currency value takes the object's currency format rather than
  its number format, as Crystal keeps one of each. The record's options agree with the
  Crystal runtime's for every number object read from both corpora but 28 currency fields,
  which the runtime reports with a leading minus their records do not hold.
- **A band holding a suppressible line or empty picture prints where Crystal prints it.**
  The empty box that holds such an object's space stood at the object's own place, and the
  engine, which takes a band's items in order of top and left, could take the hidden object
  first and place the box, and everything below it, as though the band began at the top of
  the page: a statement printed its whole page a band's offset too high once an unrelated
  object was left out. The box now starts a twip above an object of no height.
- **A growing box one line tall keeps its row's height**, as in Crystal. The engine measures
  a line in whole pixels, so a box exactly one 9.25pt line tall measured 9.75pt and grew, and
  every row of a list grew half a point. The difference now comes out of the padding below
  the line, which the text does not reach.
- **A running total that starts again when a field changes starts again with each group on
  that field**, as in Crystal, where the record on which the field changes is the first of the
  new run: a statement's interest for each property, or a ledger's running debits for each
  account. So does one whose reset formula only asks
  whether fields changed from the record before (`{T.F} <> Previous ({T.F})`, or several
  joined by Or). Both ran on over the whole report. A reset on a field the report does not
  group on, or on any other formula, still runs over the whole report, since RDL starts a
  running value again only at a group.
- **Text is set for the engine that places a line at its font's ascent**, the Reporting
  engine that draws each line's baseline its font's hhea ascent below the top of the box
  and sets lines without a LineHeight at the font's own pitch, where the engine before set
  both at the font size. The converter had placed text for that older engine, and on the
  new one nearly every report's text sat a point or more too high: the private reports
  scored 55.5 on average where they had scored 59.8, and 13 of the 14 public visual tests
  failed. They now score 67.3 and all 14 pass. The engine package moves to Majorsilence.Reporting
  27.0.0-alpha.6, the first with that engine; on 27.0.0-alpha.5 they score lower, as it places
  lines the old way.
- **Every field and text object sets its first line at Crystal's depth below its top**, in
  every family the converter holds metrics for. Crystal sets it at the font's ascent as GDI
  gives it with the point size as the em: a field's in twips whatever the report is set for,
  a text object's in whole pixels of the printer, or of the screen in a report set for No
  Printer. Against the engine's hhea ascent at the em it draws, a 10pt Arial field sat
  0.85pt high, a Tahoma one 1.7pt, a Calibri one 3.35pt and an Arial label on the screen
  1.65pt. Each now agrees with the Crystal runtime's PDF export within a tenth of a point, in
  Arial, Times New Roman, Tahoma, Verdana, Courier New, Calibri and Cambria from 5 to 24
  points. The box holds as many lines as before and grows no taller for it. A text in more
  than one font, which the engine draws all in its last font, is placed for the font most of
  it is in.
- **A box that may not grow prints as many lines as Crystal prints**: the first, and each
  after it that starts within the box at a fifth more than the pitch, or ends within it - two
  lines of 12pt in 14.4pt, seven in 84pt. The engine printed only the lines whose letters fit
  whole below the line before, so a form's two-line labels lost their second line.
- **A report that names no printer, and is not set for No Printer, is formatted for the
  default printer**, as Crystal formats it: at the printer's line pitch and with its text
  objects laid out, and its lines broken, at the printer's resolution. It was taken for a
  report set for No Printer and set for the screen, which only a report that says so (in
  record 5) is. That is 451 private reports and 89 public ones.
- **A formula whose first branch is a whole number keeps its other branches' fractions**, as
  Crystal, whose numbers are all doubles, does: `if {x} = 0 then 0 else {a} / {b} * 100`
  prints 115.43 and `if IsNull({x}) then 0 else -{x}` prints -853.75. The engine took the
  formula's type from the 0 and rounded every other branch to a whole number, 115 and -854.00,
  in an If, a Select and Crystal's own IIf and Switch.
- **IsNull of a null number is true, and a formula that reads one prints nothing, where the
  report keeps database nulls**, as in Crystal. The engine reads a null number as NaN, which
  the test took for a value: the IsNull branch was never taken and the formula printed what
  it made of the NaN.
- **A number formatted with a "%" symbol prints it**: a variance prints "115.43%" where it
  printed the bare number with every digit it had.
- **A report on the default margins sits where Crystal puts it on the page**: a quarter inch
  in from each edge for a report set for No Printer, which prints to the screen driver, and
  a sixth of an inch for one set for a printer. The default was read from the printer
  settings' orientation, a quarter inch for portrait, which put about one report in five on
  the default margins 6pt right of and below Crystal's page, or left of and above it: a
  cheque's every line and box sat a sixth of a line low and missed Crystal's. Whether the
  report is set for No Printer is read from the file (record 5), and the Crystal runtime's
  margins follow it for 970 of 985 reports on the default margins; the other 15 are set for
  a printer the runtime's machine has, and take that printer's.
- **A date and time on the machine's formats whose field prints the date alone prints the
  machine's short date**, as Crystal does: an appointment's end printed "2024-07-17 4:00:00"
  where Crystal prints "2024-07-17". The date-time record's "date only" was read only for a
  field on its own formats.
- **The visual suite reads a fixture's date and time as a date**, where it read only a date
  without a time. A column holding "2024-01-20 13:00:00" stayed a string, which no date
  format changes, so a field that Crystal prints "01/20/2024" printed the fixture's text.
- **A page footer holding fields or a subreport prints at the foot of every page**, as
  Crystal prints a page footer. RDL's PageFooter can hold neither, so the footer goes in the
  table's Footer, which printed it once, straight under the last row: a receipt's duplicate
  copy sat 25pt high, and on some the footer did not fit page 1 and took the totals with it
  to page 2. Its rows are now marked to print at the foot of each page the table is on
  (`FooterRowsAtBottomOfPage`), with their room kept free on every page. An engine without
  that setting ignores it and prints the footer as before.
- **A field whose suppress formula was commented out stays suppressed when its Suppress box
  is ticked**, as in Crystal, where a formula of nothing but comments decides nothing. The
  formula was taken to decide, and the box was not read: a receipt printed the customer
  address block its author had switched off.
- **A date whose Date Order formula reads a parameter prints in the order it picks**: a
  receipt's date printed "Jan 01, 2024", the order its record holds, where Crystal prints
  "2024 Jan, 01" for year-month-day. The formula is read and the date's format chosen from
  its value when the report runs.
- **A number parameter placed on the page takes its object's number format**, as a column
  does: a receipt's tendered amount and change printed "0" where Crystal prints "$0.00".
- **A formula that reads a null field prints nothing where the report keeps database nulls**,
  as in Crystal. With "Convert Database NULL Values to Default" off, Crystal stops a formula
  at the first null field it reads, unless the formula tests it with IsNull first or uses
  "Default Values For Nulls", and so do the formulas that read that one. The null was read
  as "" or 0 instead: a notice's name and address, one of its columns null, printed seven
  lines where Crystal printed none, and grew its band by them. The report's two null options
  and each formula's null treatment are read from the file and agree with the Crystal
  runtime's for every report and every formula tested that still compiles.
- **A null field reads as its type's default where the report converts database nulls**, as
  the Crystal runtime reads it with "Convert Database NULL Values to Default" on: "" for a
  string, 0 for a number and False for a boolean, whether the table holds the null or a
  record has no match across an outer join. IsNull of a database field is False, a null
  number prints 0.00, a formula adds it as 0, and Count, Average and Minimum take it as a
  value. The null stayed a null instead: `if IsNull({x}) then "A" else "B"` printed "A"
  where Crystal prints "B", a number plus a null printed nothing, and an average skipped
  the record. A null date still prints blank, as Crystal prints its default date.
- **A report set for a printer sets its lines at the printer's pitch**, as Crystal does:
  Arial 8, 9 and 10 at 9.25, 10.2 and 11.4pt, and Times New Roman 9 at 10.55. Every report
  was set at the screen's pitch, which Crystal uses only for a report set for no printer, and
  lines in the rest came out up to a point and a half further apart each: a three-line 9pt
  address took 36pt where Crystal fits it in 31.65, and every row it was in grew. The printer
  the report is set for is read from the file (`ReportDefinition.PrinterName`), and a
  subreport takes its main report's. The pitch is the font's ascent, descent and leading at
  600 dpi, which agrees to the twip with every pitch measured through the Crystal runtime.
- **A growing field or text object prints no more lines than its "maximum number of lines"**,
  and its band grows no further for it, as in Crystal. The limit was not read, and a
  five-line name and address that ran to seven printed all seven and pushed the rest of the
  band down. It is read for fields and text objects alike, and agrees with the Crystal
  runtime's for nearly every growing object of the corpora.
- **An on-demand subreport prints its caption and nothing of its content**, as Crystal does:
  its caption formula's value, or with none its report's name. It ran in full where it was
  placed, and a trial balance's per-account detail made every account's row a dozen lines
  tall. The on-demand flag and the caption formula are read from the file and agree with the
  Crystal runtime's for every placed subreport of the corpora.
- **A framed growing object moves nothing below it in its band when it grows**, as Crystal
  draws it over what is there. It pushed everything below it down by its growth: a notice's
  framed account details, grown four lines, moved the paragraph beneath them 65pt down.
- **A growing object's room ends at its band's own bottom**, not at the bottom of a line drawn
  from the band down into a later section. A purchase order's column rules gave its addresses
  room 54pt past the band, and every band was that much taller.
- **A statement, notice or letter set to start each group on a new page prints one group to
  a page**, as Crystal does, where page 1 ran several together. New Page Before and After
  set on an area as a whole, rather than on one of its sections, were not read, and group
  footer areas and form letters' details areas commonly set them so. One set on a footer
  section other than the level's first was dropped, and so was a page-break formula on a group with no detail
  columns. The areas' settings agree with the Crystal runtime's for every area of all three
  corpora.
- **A report footer that starts a new page, and a report header that ends one, ask for the
  break on their band's row.** The engine breaks a table there from its next release; until
  then the footer still prints straight after the last group.
- **With no rows, a grouped report prints each group section and its Details once**, their
  fields blank, as Crystal does when no record is left: a collection letter laid out in group
  sections prints the letter. It printed a blank page, since a table group with no rows
  prints nothing. A summary in that pass prints nothing, as Crystal's does.
- **With no rows, an ungrouped report prints its Details once and a subreport its group
  sections and Details once**, their fields blank, as the Crystal runtime does. They printed
  nothing between the report header and footer. A group section written outside the
  details table, and an object lifted out of one, print in that pass too, where they were
  hidden. In that pass a formula that reads the data prints nothing and a colour formula on
  the record number colours nothing, as in Crystal; a formula of parameters still prints.
- **A group header holding only a picture, a box or a subreport prints no group name**, as in
  Crystal. One was made up for it, so a bill's banner printed its account code above the
  picture. An empty group header of no height takes no space, where it took a line, pushing
  a receipt's invoice lines a line down.
- **A text object prints its text when a field or parameter in it has no value**, the empty
  field printing nothing, as in Crystal. "Account: {@Code}" with no code printed nothing at
  all.
- **Sections hidden for drill-down no longer print.** A summary report that keeps its details
  (and often its group footers) for drill-down, rather than suppressing them, printed every
  detail row. The area-level "Hide (Drill-Down OK)" and suppress flags are now read, and
  agree with the Crystal runtime's for every report in the public and third-party corpora.
- **A suppressed report header takes no space.** It was not drawn but still pushed the rest
  of the report down by its height: four blank inches on Top5USA-piechart.
- **An empty Report Comments field prints nothing**, where it printed two quote marks.
- **A field placed in a group header or footer prints**, where the band's own cells did not
  write it. Only a field matching a detail column had a cell, so a formula there, or a
  database field the details do not show, was dropped.
- **A subreport is reached by the name Crystal gives it**, such as "CanadaOrders.rpt", as
  well as by its placed object's name. `SubreportData` and `SubreportParameters` naming a
  subreport as the Crystal runtime does were skipped when the report had more than one.
  `ReportEngine.Analyze` now reports the runtime's names.
- **A group section written outside the details table is hidden when there are no rows.**
- **A running total adds only the records its formula picks, and starts again where it is
  set to** (`RunningTotalField.EvaluateOn`, `ResetOn` and their conditions), where it added
  every record from the start of the report. A statement's interest, a total of the lines
  whose type is "Interest" reset for each property, was the sum of every balance, and the
  amount due came to nothing. A total reset on a change of group runs within that group.
- **Every font is the size Crystal draws it, to the twentieth of a point** (#23). A
  converted report's font sizes are now the ones Crystal's own PDF export writes. Bold text
  below about 15pt had been off by up to a third of a point, and 10pt Courier New by half a
  point. Across 78 public reports, 262 of the 306 distinct sizes Crystal writes now match
  exactly, against 137 before; nearly all the rest are chart, cross-tab and map text.
  Bold Arial at 10pt is now 8.75pt, where it was 8.95.
- **`crystalcli verify` can report an error** (#17). It looked for messages starting "Error"
  or "Fatal", which the engine never writes, so every file passed. All three corpora still
  verify clean with the working check.

**Changed**

- **The engine is Majorsilence.Reporting 27.0.0-alpha.4**, on Majorsilence.Forms 26.11.8.
  A pie's slices are filled as wedges, where each was a circle segment; a chart's category
  axis prints the category's label; a cross-tab total set to print first prints first; and
  a colour formula on the record number colours every row, where every fourth was missed.
  A doughnut chart now keeps its hole.
- **The engine moved to Majorsilence.Reporting 27 at 27.0.0-alpha.2**, a pre-release, and
  the package referenced is `Majorsilence.Reporting.RdlEngine` rather than its `.SkiaSharp`
  alias. A table with no rows now prints its header and footer, so a report rendered with no data
  prints its column labels and report header, and a subreport its report footer. A
  free-form subreport printed 16pt or more right of its place on this engine, its offset
  counted twice; the converter no longer repeats it.
- **`RuntimeOverrides.SortByFieldName` does what Crystal's callers do**: it regroups a grouped
  report on the field, replaces the first record sort of an ungrouped one, and warns, changing
  nothing, on a report with neither. It used to add a sort when the report had none.
- **Each RDL field's `DataField` names its table** ("Orders.Customer ID"), so two tables
  with a column of the same name no longer collide in the flattened dataset. The RDL field
  names, and so every expression, are unchanged. The engine adds the qualified names to a
  pushed table that has only the bare ones, for `Data` and `SubreportData` alike.
- **A converted report's query is its own.** It selects every column of every table and
  joins them as the links say, and its data provider is the one the report connects
  through (ODBC or OLE DB) rather than always SQL.

## v0.3.2

**Changed**

- **The engine is Majorsilence.Reporting 26.0.7.** Two of its fixes reach this package:
  - A subreport with no details prints when it has no rows. A subreport that shows the
    parameter values its parent passed was blank; it now prints them, as Crystal does.
  - On Linux and macOS, PDFs use the fonts installed there by the family they declare, so a
    report in Arial gets Arial where it is installed rather than Liberation Sans.

**Known gaps** are those of v0.3.1. A subreport with a Details section still prints nothing
when it has no rows; Crystal prints its headers.

## v0.3.1

**Fixed**

- **A placed subreport is framed, sized and stacked as Crystal draws it** (#37). The
  subreport object's border is read and drawn as its frame; the subreport prints at its own
  position rather than directly under the item above it; a full-width band in it ends at its
  edge rather than the page's; and a second report-header section prints below the first
  instead of over it, in any report. CrystalCmd's subreport-data scenario rises from 67.9%
  to 88.0% ink agreement against Crystal.

## v0.3.0

**Added**

- **Data for subreports.** `RuntimeOverrides.SubreportData` maps a subreport name to the
  one flattened table it renders from, as `RuntimeOverrides.Data` is the main report's.
  Names match case-insensitively; a name that matches no subreport is a warning. No engine
  change was needed: `RptEngine` hands each subreport its table as the engine loads it.
  Until Reporting #345, a subreport given no rows still draws nothing.
- `RdlConverter.Description`, and a `keyedDescriptions` option on
  `RenderPrep.ConvertWithSubreports`, which writes each subreport companion's file stem as
  its Description so a renderer can tell subreports apart while they load.

**Known gaps** are those of v0.2.1, except that data can now be pushed to a subreport.

## v0.2.1

**Fixed**

- **An empty page header still takes its height above a report's Details**, in a report
  that reads no table. 0.2.0 dropped it, which put CrystalCmd's plain sample's text 0.42in
  above Crystal's. A section suppressed outright is now neither drawn nor spaced there, as
  in Crystal. Private corpus: 2 reports have their Details placed lower.

## v0.2.0

Three fixes found by CrystalCmd's acceptance corpus, which renders the same requests through
the Crystal runtime and through this engine and compares the pages.

**Fixed**

- **A report that reads no table prints its Details once**, as Crystal does (#32). Such a
  report rendered blank: its Details went nowhere, or into a table that prints nothing over
  no rows. Its page header and Details sections are now body bands, and the formulas placed
  there are written as expressions. Private corpus: 11 reports with Details content that
  was blank now print it.
- **A section's background colour is drawn across its band** (#34). The colour is read
  from the section's properties and drawn on table rows, free-form sections, body bands and
  the RDL page header and footer. An object's own colour still wins.
- **A report that follows its printer prints on the paper its settings name** (#33). The
  page record's flag says whether the stored page is the template's own. When it is not,
  the template's printer settings name the paper and orientation. Against the Crystal
  runtime's own page, private templates go from 2,072 to 2,163 of 2,203 matching, and none
  that matched stops.

**Added**

- `PageLayout.PaperFromPrinter` marks a template that prints on its printer's default
  paper, and `RuntimeOverrides.PrinterPaper` lays such a report out on the paper a host's
  printer holds. Given A4, the paper of the machine the references come from, 2,201 of the
  2,203 private templates match Crystal's page.
- `Section.BackColor`.
- `ReportDefinition.Page` is settable.

**Known gaps** are those of v0.1.0, and one more: a subreport that reads no table carries
its bands but draws nothing, because the engine runs a subreport only when one of its
datasets returns a row ([Reporting #345](https://github.com/majorsilence/Reporting/issues/345)).

## v0.1.0 — first preview

The first published packages: `Majorsilence.Crystal.Model`, `.Parser`, `.Converter`,
`.Runtime`, `.RptEngine` and `.Cli`. A preview: the render path is measured on plain
tabular reports and structurally verified on everything else.

**What it does**

- Parses a Crystal Reports `.rpt` (OLE compound document, TSLV records) into a model:
  sections, fields, formulas, parameters, groups, running totals, objects with their
  positions and formats, subreports, charts, cross-tabs, embedded images.
- Converts the model to SSRS 2005 RDL: tables with group bands, page and report bands,
  formulas transpiled from Crystal and Basic syntax (a measured subset of the language,
  including the arithmetic, rounding and conditional semantics the Crystal runtime uses),
  parameters, subreport links, a first cross-tab axis and cell, single-series charts.
- Renders the RDL on the Majorsilence.Reporting engine (26.0.6, SkiaSharp build) to PDF,
  CSV, Excel (`.xlsx`) and RTF, with pushed data, parameters read by their declared type,
  and runtime overrides for formulas, record selection, sort, and object suppress, resize,
  move, text and can-grow. It never opens the connection a template names.

**What is measured**

- 11 public reports rendered with data score 86–99% ink agreement against Crystal's own
  PDF output. Subreports, cross-tabs and charts have no data fixtures and are not measured.
- Every report in three corpora (88 public, 114 third-party, 2,324 private) parses,
  converts and loads in the engine with 0 errors; a deliberately broken control still
  flags 87 of 88.

**Known gaps** (see ROADMAP.md, Stages 2 and 3)

- One flattened data table per report; the file's table links are not decoded, so a
  multi-table report needs its data joined before it is pushed.
- No data can be pushed to a subreport.
- The report's own sort order is not decoded (`SortByFieldName` supplies one).
- Formula-driven page breaks on the Details section, Crystal variable declarations, and
  the export types with no engine equivalent (the template itself, plain text, Word) are
  not expressed.
