import { Component, EventEmitter, Input, Output } from '@angular/core';
import { FormsModule } from '@angular/forms';

export interface FilterOption { value: string; label: string; }

/**
 * Shared filter bar for the pages that query something (audit trail, live logs).
 *
 * The common parts - free-text search, one dropdown filter, Apply/Reset and an error line -
 * live here once so both pages behave identically and a fix lands in one place. Anything
 * specific to a page (date inputs, log file picker, Copy button) is projected in through the
 * `extra` slot, so this component never has to know what kind of page it is on.
 */
@Component({
  selector: 'app-filter-bar',
  standalone: true,
  imports: [FormsModule],
  // Two-way binding (Angular 16/17 style, no @Model): the parent writes [selected] and the
  // bar pushes the edited value back through selectedChange, which is what [(selected)] needs.
  template: `
    <div class="row">
      <!-- Page-specific controls first: dates read left-to-right as the start of a query. -->
      <ng-content select="[extra]"></ng-content>

      @if (options.length) {
        <select [ngModel]="selected" [name]="selectName"
                (ngModelChange)="setValue($event)">
          <option value="">{{allLabel}}</option>
          @for (o of options; track o.value) { <option [value]="o.value">{{o.label}}</option> }
        </select>
      }

      <input [placeholder]="searchPlaceholder" [ngModel]="search" [name]="searchName"
             (ngModelChange)="setSearch($event)"
             (keyup.enter)="apply.emit()">
      <button (click)="apply.emit()" [disabled]="busy">{{applyLabel}}</button>
      <button (click)="reset()">{{resetLabel}}</button>

      <!-- Page-specific trailing actions (Clear, Copy...) go at the right end. -->
      <ng-content select="[actions]"></ng-content>
    </div>

    @if (error) { <p class="error">{{error}}</p> }
  `
})
export class FilterBarComponent {
  /** Dropdown choices; an empty list hides the dropdown entirely. */
  @Input() options: FilterOption[] = [];
  @Input() allLabel = 'All';
  @Input() searchPlaceholder = 'Search';
  @Input() applyLabel = 'Apply';
  @Input() resetLabel = 'Reset';
  /** Names must be unique per page or two bars on one page collide in ngModel. */
  @Input() selectName = 'filterSelect';
  @Input() searchName = 'filterSearch';

  @Input() selected = '';
  @Input() search = '';
  @Input() error = '';
  @Input() busy = false;

  /** Emitted on Apply, Enter, or a dropdown change. The parent reads selected/search. */
  @Output() apply = new EventEmitter<void>();
  /** Emitted after the inputs have been cleared; the parent re-queries and clears its own state. */
  @Output() resetted = new EventEmitter<void>();

  // Declared as outputs named exactly `<input>Change` so [(selected)] and [(search)] bind.
  @Output('selectedChange') readonly selectedChange = new EventEmitter<string>();
  @Output('searchChange') readonly searchChange = new EventEmitter<string>();

  /** A dropdown choice is an immediate query: waiting for Apply adds no information. */
  setValue(value: string) {
    this.selected = value;
    this.selectedChange.emit(value);
    this.apply.emit();
  }

  setSearch(value: string) {
    this.search = value;
    this.searchChange.emit(value);
  }

  reset() {
    this.selected = '';
    this.search = '';
    this.error = '';
    this.selectedChange.emit('');
    this.searchChange.emit('');
    this.resetted.emit();
  }
}
